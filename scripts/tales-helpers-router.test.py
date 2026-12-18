#!/usr/bin/env python3
"""Focused tests for scripts/tales-helpers-router.py."""
from __future__ import annotations

import importlib.util
import json
import sys
import threading
import unittest
import urllib.request
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path

ROUTER_PATH = Path(__file__).with_name("tales-helpers-router.py")
spec = importlib.util.spec_from_file_location("tales_helpers_router", ROUTER_PATH)
assert spec and spec.loader
router = importlib.util.module_from_spec(spec)
sys.modules[spec.name] = router
spec.loader.exec_module(router)


class RouterPoolTests(unittest.TestCase):
    def test_ring_buffer_alternates_when_idle(self) -> None:
        pool = router.RouterPool(
            {
                "backends": [
                    {"id": "m5", "url": "http://127.0.0.1:1"},
                    {"id": "nimo", "url": "http://127.0.0.1:2"},
                    {"id": "box3", "url": "http://127.0.0.1:3"},
                ]
            }
        )
        picks = []
        for _ in range(6):
            b = pool.acquire_backend()
            assert b is not None
            picks.append(b.id)
            pool.release_backend(b, 50.0, ok=True)
        self.assertEqual(picks, ["m5", "nimo", "box3", "m5", "nimo", "box3"])

    def test_prefers_quiet_backend_over_busy_gpu(self) -> None:
        pool = router.RouterPool(
            {
                "backends": [
                    {"id": "m5", "url": "http://127.0.0.1:1"},
                    {"id": "nimo", "url": "http://127.0.0.1:2"},
                ],
                "busy_gpu_threshold": 50.0,
                "busy_penalty": 2.0,
            }
        )
        pool.backends[0].gpu_util = 92.0  # m5 busy
        pool.backends[1].gpu_util = 0.0   # nimo quiet
        b1 = pool.acquire_backend()
        assert b1 is not None
        self.assertEqual(b1.id, "nimo")
        # Even with 1 inflight on nimo (load=1.0), it's still less than m5 (load=2.0)
        b2 = pool.acquire_backend()
        assert b2 is not None
        self.assertEqual(b2.id, "nimo")
        pool.release_backend(b1, 40.0, ok=True)
        pool.release_backend(b2, 40.0, ok=True)

    def test_http_failover_and_alias_rewrite(self) -> None:
        received_models: list[str] = []

        class FailingHandler(BaseHTTPRequestHandler):
            def log_message(self, fmt: str, *args) -> None:
                return

            def do_POST(self) -> None:
                self.send_response(503)
                self.end_headers()
                self.wfile.write(b'{"error":"overloaded"}')

        class GoodHandler(BaseHTTPRequestHandler):
            def log_message(self, fmt: str, *args) -> None:
                return

            def do_POST(self) -> None:
                n = int(self.headers.get("Content-Length", "0"))
                data = json.loads(self.rfile.read(n).decode("utf-8"))
                received_models.append(data["model"])
                out = json.dumps({"choices": [{"message": {"content": "ok"}}]}).encode("utf-8")
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(out)))
                self.end_headers()
                self.wfile.write(out)

        bad_srv = HTTPServer(("127.0.0.1", 0), FailingHandler)
        good_srv = HTTPServer(("127.0.0.1", 0), GoodHandler)
        threading.Thread(target=bad_srv.serve_forever, daemon=True).start()
        threading.Thread(target=good_srv.serve_forever, daemon=True).start()

        pool = router.RouterPool(
            {
                "backends": [
                    {"id": "bad", "url": f"http://127.0.0.1:{bad_srv.server_port}"},
                    {"id": "good", "url": f"http://127.0.0.1:{good_srv.server_port}"},
                ],
                "model_aliases": {"tales-porter-v3-lfm25-1.2b-Q8_0": "porter-speedy"},
            }
        )
        proxy = router.ThreadingHTTPServer(("127.0.0.1", 0), router.make_handler(pool))
        threading.Thread(target=proxy.serve_forever, daemon=True).start()
        try:
            body = json.dumps({"model": "tales-porter-v3-lfm25-1.2b-Q8_0", "messages": []}).encode("utf-8")
            req = urllib.request.Request(
                f"http://127.0.0.1:{proxy.server_port}/api/v1/chat/completions",
                data=body,
                headers={"Content-Type": "application/json"},
            )
            with urllib.request.urlopen(req, timeout=5) as resp:
                self.assertEqual(resp.status, 200)
                self.assertEqual(resp.headers.get("X-Tales-Backend"), "good")
                payload = json.loads(resp.read().decode("utf-8"))
                self.assertEqual(payload["choices"][0]["message"]["content"], "ok")
            self.assertEqual(received_models, ["porter-speedy"])
        finally:
            proxy.shutdown()
            proxy.server_close()
            bad_srv.shutdown()
            bad_srv.server_close()
            good_srv.shutdown()
            good_srv.server_close()

    def test_priority_teacher_takeover_and_spillover(self) -> None:
        pool = router.RouterPool(
            {
                "backends": [
                    {
                        "id": "gpu-lab-teacher",
                        "url": "http://127.0.0.1:10",
                        "priority": 0,
                        "max_inflight": 1,
                        "serves_models": ["porter-teacher", "porter-accurate", "porter-speedy"],
                    },
                    {"id": "den-m5", "url": "http://127.0.0.1:11", "priority": 1},
                    {"id": "den-nimo", "url": "http://127.0.0.1:12", "priority": 1},
                ]
            }
        )
        # Sir is NOT served by gpu-lab-teacher -> goes straight to Halos
        b_sir = pool.acquire_backend(model="sir")
        assert b_sir is not None
        self.assertIn(b_sir.id, ("den-m5", "den-nimo"))
        pool.release_backend(b_sir, 40.0, ok=True)

        # Porter-accurate IS served by priority-0 teacher -> teacher takes over
        b_p1 = pool.acquire_backend(model="porter-accurate")
        assert b_p1 is not None
        self.assertEqual(b_p1.id, "gpu-lab-teacher")

        # While teacher is at max_inflight=1, a concurrent Porter call spills over to Halos
        b_p2 = pool.acquire_backend(model="porter-accurate")
        assert b_p2 is not None
        self.assertIn(b_p2.id, ("den-m5", "den-nimo"))
        pool.release_backend(b_p1, 120.0, ok=True)
        pool.release_backend(b_p2, 60.0, ok=True)

        # When teacher goes unhealthy, Porter seamlessly falls back to Halos
        pool.backends[0].healthy = False
        b_p3 = pool.acquire_backend(model="porter-speedy")
        assert b_p3 is not None
        self.assertIn(b_p3.id, ("den-m5", "den-nimo"))
        pool.release_backend(b_p3, 50.0, ok=True)

    def test_mapped_backend_selection_checks_forwarded_model(self) -> None:
        incompat_hits: list[str] = []
        compat_hits: list[str] = []

        class IncompatHandler(BaseHTTPRequestHandler):
            def log_message(self, fmt: str, *args) -> None:
                return

            def do_POST(self) -> None:
                n = int(self.headers.get("Content-Length", "0"))
                data = json.loads(self.rfile.read(n).decode("utf-8"))
                incompat_hits.append(data["model"])
                self.send_response(404)
                self.end_headers()
                self.wfile.write(b'{"error":"model not found"}')

        class CompatHandler(BaseHTTPRequestHandler):
            def log_message(self, fmt: str, *args) -> None:
                return

            def do_POST(self) -> None:
                n = int(self.headers.get("Content-Length", "0"))
                data = json.loads(self.rfile.read(n).decode("utf-8"))
                compat_hits.append(data["model"])
                out = json.dumps({"choices": [{"message": {"content": "ok"}}]}).encode("utf-8")
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(out)))
                self.end_headers()
                self.wfile.write(out)

        incompat_srv = HTTPServer(("127.0.0.1", 0), IncompatHandler)
        compat_srv = HTTPServer(("127.0.0.1", 0), CompatHandler)
        threading.Thread(target=incompat_srv.serve_forever, daemon=True).start()
        threading.Thread(target=compat_srv.serve_forever, daemon=True).start()

        pool = router.RouterPool(
            {
                "backends": [
                    {
                        "id": "incompat",
                        "url": f"http://127.0.0.1:{incompat_srv.server_port}",
                        "priority": 0,
                        "model_map": {"porter-speedy": "porter-v4"},
                    },
                    {
                        "id": "compat",
                        "url": f"http://127.0.0.1:{compat_srv.server_port}",
                        "priority": 1,
                    },
                ]
            }
        )
        # Backend 0 lists the unmapped name "porter-speedy", NOT the mapped "porter-v4" that forwarding sends.
        pool.backends[0].models = ["porter-speedy"]
        pool.backends[1].models = ["porter-speedy"]

        self.assertFalse(pool.backends[0].supports_model("porter-speedy"))
        self.assertTrue(pool.backends[1].supports_model("porter-speedy"))

        proxy = router.ThreadingHTTPServer(("127.0.0.1", 0), router.make_handler(pool))
        threading.Thread(target=proxy.serve_forever, daemon=True).start()
        try:
            for _ in range(2):
                body = json.dumps({"model": "porter-speedy", "messages": []}).encode("utf-8")
                req = urllib.request.Request(
                    f"http://127.0.0.1:{proxy.server_port}/api/v1/chat/completions",
                    data=body,
                    headers={"Content-Type": "application/json"},
                )
                with urllib.request.urlopen(req, timeout=5) as resp:
                    self.assertEqual(resp.status, 200)
                    self.assertEqual(resp.headers.get("X-Tales-Backend"), "compat")
            self.assertEqual(incompat_hits, [])
            self.assertEqual(compat_hits, ["porter-speedy", "porter-speedy"])
        finally:
            proxy.shutdown()
            proxy.server_close()
            incompat_srv.shutdown()
            incompat_srv.server_close()
            compat_srv.shutdown()
            compat_srv.server_close()


if __name__ == "__main__":
    unittest.main()
