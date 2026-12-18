#!/usr/bin/env python3
"""Lightweight OpenAI-compatible router for Tales specialist helpers (Porter, Sir, Osiris).

Zero external dependencies (Python 3 stdlib only). Routes requests across configured
llama-server helper backends using:
  1. Health filtering + automatic single-retry failover on connection/5xx errors
  2. Effective load score = inflight requests + busy penalty (from optional den-resources telemetry)
  3. Ring-buffer round-robin cursor across equally loaded backends (m5 -> nimo -> m5 -> ...)

Adding a future serving host is a one-line addition to backends.json.
"""

from __future__ import annotations

import argparse
import http.client
import json
import os
import signal
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import dataclass, field
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from typing import Any


DEFAULT_CONFIG: dict[str, Any] = {
    "backends": [
        {"id": "den-m5", "url": "http://192.168.1.24:13310", "resource_host": "den-m5"},
        {"id": "den-nimo", "url": "http://192.168.1.23:13310", "resource_host": "den-nimo"},
    ],
    "model_aliases": {
        "porter": "porter-speedy",
        "tales-porter-v3-lfm25-1.2b-Q8_0": "porter-speedy",
        "user.tales-porter-v3-lfm25-1.2b-Q8_0": "porter-speedy",
        "tales-porter-v3-qwen35-2b-Q8_0": "porter-accurate",
        "user.tales-porter-v3-qwen35-2b-Q8_0": "porter-accurate",
        "tales-parser-v2-1.7b-Q8_0": "sir",
        "user.tales-parser-v2-1.7b-Q8_0": "sir",
        "tales-model-b-v5b-1.7b-Q8_0": "osiris",
        "user.tales-model-b-v5b-1.7b-Q8_0": "osiris",
    },
    "health_interval_sec": 10.0,
    "resources_interval_sec": 15.0,
    "cooldown_sec": 15.0,
    "request_timeout_sec": 60.0,
    "busy_gpu_threshold": 50.0,
    "busy_penalty": 2.0,
}


@dataclass
class BackendState:
    id: str
    url: str
    resource_host: str | None = None
    priority: int = 1
    max_inflight: int | None = None
    serves_models: list[str] = field(default_factory=list)
    model_map: dict[str, str] = field(default_factory=dict)
    healthy: bool = True
    cooldown_until: float = 0.0
    inflight: int = 0
    total_requests: int = 0
    total_errors: int = 0
    ewma_ms: float = 0.0
    last_error: str | None = None
    last_health_at: float = 0.0
    models: list[str] = field(default_factory=list)
    gpu_util: float | None = None
    comfy_running: int = 0
    lemonade_busy: bool = False

    def is_available(self, now: float) -> bool:
        return self.healthy and now >= self.cooldown_until

    def map_model(self, model: str | None) -> str | None:
        if not model:
            return model
        return self.model_map.get(model, model)

    def supports_model(self, model: str | None) -> bool:
        if not model:
            return True
        if self.serves_models:
            return model in self.serves_models
        mapped = self.map_model(model)
        if self.models:
            return model in self.models or (mapped is not None and mapped in self.models)
        return True

    def has_capacity(self) -> bool:
        return self.max_inflight is None or self.inflight < self.max_inflight

    def effective_load(self, busy_gpu_threshold: float, busy_penalty: float) -> float:
        score = float(self.inflight)
        if self.comfy_running > 0 or self.lemonade_busy:
            score += busy_penalty
        elif self.gpu_util is not None and self.gpu_util >= busy_gpu_threshold:
            score += busy_penalty
        # Mild tie-break if one backend is noticeably slower (>2x slower under load)
        if self.ewma_ms > 1000.0:
            score += 0.5
        return score


class RouterPool:
    def __init__(self, config: dict[str, Any], config_path: str | None = None) -> None:
        self._lock = threading.Lock()
        self._config_path = config_path
        self._rr_cursor = 0
        self._stop = threading.Event()
        self._apply_config(config)

    def _apply_config(self, config: dict[str, Any]) -> None:
        merged = dict(DEFAULT_CONFIG)
        merged.update(config)
        self.health_interval = float(merged["health_interval_sec"])
        self.resources_interval = float(merged["resources_interval_sec"])
        self.cooldown_sec = float(merged["cooldown_sec"])
        self.request_timeout = float(merged["request_timeout_sec"])
        self.busy_gpu_threshold = float(merged["busy_gpu_threshold"])
        self.busy_penalty = float(merged["busy_penalty"])
        self.model_aliases: dict[str, str] = dict(merged.get("model_aliases") or {})

        old_by_id = {b.id: b for b in getattr(self, "backends", [])}
        new_backends: list[BackendState] = []
        for entry in merged.get("backends") or []:
            bid = str(entry["id"])
            url = str(entry["url"]).rstrip("/")
            rhost = entry.get("resource_host")
            prio = int(entry.get("priority", 1))
            max_inf = int(entry["max_inflight"]) if entry.get("max_inflight") is not None else None
            serves = [str(m) for m in (entry.get("serves_models") or []) if str(m).strip()]
            mmap = {str(k): str(v) for k, v in (entry.get("model_map") or {}).items()}
            prev = old_by_id.get(bid)
            if prev is not None and prev.url == url:
                prev.resource_host = rhost
                prev.priority = prio
                prev.max_inflight = max_inf
                prev.serves_models = serves
                prev.model_map = mmap
                new_backends.append(prev)
            else:
                new_backends.append(
                    BackendState(
                        id=bid,
                        url=url,
                        resource_host=rhost,
                        priority=prio,
                        max_inflight=max_inf,
                        serves_models=serves,
                        model_map=mmap,
                    )
                )
        self.backends = new_backends
        if self.backends:
            self._rr_cursor %= len(self.backends)

    def reload_config(self) -> None:
        if not self._config_path or not os.path.exists(self._config_path):
            return
        try:
            with open(self._config_path, "r", encoding="utf-8") as f:
                cfg = json.load(f)
            with self._lock:
                self._apply_config(cfg)
            print(f"[router] reloaded config from {self._config_path} ({len(self.backends)} backends)", flush=True)
        except Exception as exc:
            print(f"[router] failed to reload {self._config_path}: {exc}", file=sys.stderr, flush=True)

    def resolve_model(self, model: str | None) -> str | None:
        if not model:
            return model
        with self._lock:
            return self.model_aliases.get(model, model)

    def acquire_backend(self, exclude_ids: set[str] | None = None, model: str | None = None) -> BackendState | None:
        now = time.monotonic()
        excluded = exclude_ids or set()
        with self._lock:
            n = len(self.backends)
            if n == 0:
                return None

            # Build ring-buffer ordered candidate indices starting at _rr_cursor
            ordered_indices = [(self._rr_cursor + offset) % n for offset in range(n)]
            candidates = [
                (idx, self.backends[idx])
                for idx in ordered_indices
                if self.backends[idx].id not in excluded
                and self.backends[idx].is_available(now)
                and self.backends[idx].supports_model(model)
            ]
            # Prefer backends with remaining capacity; if a priority-0 teacher tier has capacity,
            # restrict to that highest priority tier (otherwise seamlessly spill over to lower tiers).
            with_cap = [item for item in candidates if item[1].has_capacity()]
            if with_cap:
                candidates = with_cap
            if candidates:
                best_prio = min(item[1].priority for item in candidates)
                candidates = [item for item in candidates if item[1].priority == best_prio]
            else:
                # Fallback: try any non-excluded backend supporting model even if in cooldown/unhealthy
                candidates = [
                    (idx, self.backends[idx])
                    for idx in ordered_indices
                    if self.backends[idx].id not in excluded and self.backends[idx].supports_model(model)
                ]
            if not candidates:
                candidates = [
                    (idx, self.backends[idx])
                    for idx in ordered_indices
                    if self.backends[idx].id not in excluded
                ]
            if not candidates:
                return None

            # Pick minimum effective load; Python's min() preserves first-seen order,
            # so equal loads follow the ring-buffer cursor strictly!
            best_idx, best = min(
                candidates,
                key=lambda item: item[1].effective_load(self.busy_gpu_threshold, self.busy_penalty),
            )
            best.inflight += 1
            best.total_requests += 1
            self._rr_cursor = (best_idx + 1) % n
            return best

    def release_backend(
        self,
        backend: BackendState,
        elapsed_ms: float,
        ok: bool,
        error: str | None = None,
        trip_cooldown: bool = False,
    ) -> None:
        now = time.monotonic()
        with self._lock:
            backend.inflight = max(0, backend.inflight - 1)
            if ok:
                backend.healthy = True
                backend.cooldown_until = 0.0
                backend.last_error = None
                backend.ewma_ms = elapsed_ms if backend.ewma_ms <= 0.0 else (0.75 * backend.ewma_ms + 0.25 * elapsed_ms)
            else:
                backend.total_errors += 1
                backend.last_error = error
                if trip_cooldown:
                    backend.cooldown_until = now + self.cooldown_sec

    def probe_health_once(self) -> None:
        with self._lock:
            snapshot = list(self.backends)
        for b in snapshot:
            ok = False
            models: list[str] = []
            err: str | None = None
            try:
                req = urllib.request.Request(f"{b.url}/v1/models", method="GET")
                with urllib.request.urlopen(req, timeout=4.0) as resp:
                    if 200 <= resp.status < 300:
                        data = json.loads(resp.read().decode("utf-8"))
                        models = [str(m.get("id")) for m in data.get("data", []) if m.get("id")]
                        ok = True
                    else:
                        err = f"HTTP {resp.status}"
            except Exception as exc:
                err = str(exc)
            with self._lock:
                b.healthy = ok
                b.last_health_at = time.time()
                if ok:
                    b.models = models
                    b.last_error = None
                else:
                    b.last_error = err

    def probe_resources_once(self) -> None:
        with self._lock:
            hosts_needed = {b.resource_host for b in self.backends if b.resource_host}
        if not hosts_needed:
            return
        try:
            proc = subprocess.run(
                ["den-tool", "resources", "status", "--json"],
                capture_output=True,
                text=True,
                timeout=8.0,
                check=False,
            )
            if proc.returncode != 0 or not proc.stdout.strip():
                return
            payload = json.loads(proc.stdout)
        except Exception:
            return

        by_host: dict[str, dict[str, Any]] = {}
        for h in payload.get("hosts", []):
            hid = h.get("id")
            if hid in hosts_needed:
                by_host[hid] = h

        with self._lock:
            for b in self.backends:
                h = by_host.get(b.resource_host or "")
                if not h or h.get("stale"):
                    continue
                gpus = (h.get("telemetry") or {}).get("gpus") or []
                utils = [float(g["utilization_percent"]) for g in gpus if g.get("utilization_percent") is not None]
                b.gpu_util = max(utils) if utils else None
                comfy_running = 0
                for app in h.get("apps") or []:
                    if app.get("kind") == "comfy":
                        comfy_running += int(app.get("running") or 0)
                b.comfy_running = comfy_running

    def start_background_probes(self) -> None:
        self.probe_health_once()
        self.probe_resources_once()

        def health_loop() -> None:
            while not self._stop.wait(self.health_interval):
                self.probe_health_once()

        def resources_loop() -> None:
            while not self._stop.wait(self.resources_interval):
                self.probe_resources_once()

        threading.Thread(target=health_loop, name="health-probe", daemon=True).start()
        threading.Thread(target=resources_loop, name="resources-probe", daemon=True).start()

    def stop(self) -> None:
        self._stop.set()

    def aggregated_models(self) -> dict[str, Any]:
        seen: dict[str, dict[str, Any]] = {}
        with self._lock:
            for b in self.backends:
                if not b.healthy:
                    continue
                for mid in b.models:
                    if mid not in seen:
                        seen[mid] = {
                            "id": mid,
                            "object": "model",
                            "owned_by": "tales-helpers",
                        }
            aliases = dict(self.model_aliases)
        return {
            "object": "list",
            "data": list(seen.values()),
            "aliases": aliases,
        }

    def status_snapshot(self) -> dict[str, Any]:
        now = time.monotonic()
        with self._lock:
            items = []
            healthy_count = 0
            for b in self.backends:
                avail = b.is_available(now)
                if b.healthy:
                    healthy_count += 1
                items.append(
                    {
                        "id": b.id,
                        "url": b.url,
                        "priority": b.priority,
                        "max_inflight": b.max_inflight,
                        "serves_models": b.serves_models,
                        "healthy": b.healthy,
                        "available": avail,
                        "inflight": b.inflight,
                        "effective_load": round(b.effective_load(self.busy_gpu_threshold, self.busy_penalty), 2),
                        "total_requests": b.total_requests,
                        "total_errors": b.total_errors,
                        "ewma_ms": round(b.ewma_ms, 1),
                        "gpu_util": b.gpu_util,
                        "comfy_running": b.comfy_running,
                        "models": b.models,
                        "last_error": b.last_error,
                    }
                )
            return {
                "status": "ok" if healthy_count > 0 else "degraded",
                "healthy_backends": healthy_count,
                "total_backends": len(self.backends),
                "rr_cursor": self._rr_cursor,
                "backends": items,
                "model_aliases": dict(self.model_aliases),
            }


def normalize_api_path(path: str) -> str:
    if path.startswith("/api/v1/"):
        return "/v1/" + path[len("/api/v1/"):]
    return path


def make_handler(pool: RouterPool) -> type[BaseHTTPRequestHandler]:
    class HelperRouterHandler(BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"

        def log_message(self, format: str, *args: Any) -> None:
            # Keep journald logs concise; errors still print explicitly.
            return

        def _send_json(self, code: int, obj: Any, extra_headers: dict[str, str] | None = None) -> None:
            body = json.dumps(obj).encode("utf-8")
            self.send_response(code)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            if extra_headers:
                for k, v in extra_headers.items():
                    self.send_header(k, v)
            self.end_headers()
            self.wfile.write(body)

        def _send_raw(
            self,
            code: int,
            body: bytes,
            content_type: str = "application/json",
            extra_headers: dict[str, str] | None = None,
        ) -> None:
            self.send_response(code)
            self.send_header("Content-Type", content_type)
            self.send_header("Content-Length", str(len(body)))
            if extra_headers:
                for k, v in extra_headers.items():
                    self.send_header(k, v)
            self.end_headers()
            self.wfile.write(body)

        def do_GET(self) -> None:
            parsed = urllib.parse.urlsplit(self.path)
            norm = normalize_api_path(parsed.path)
            if norm in ("/health", "/v1/health"):
                snap = pool.status_snapshot()
                code = 200 if snap["healthy_backends"] > 0 else 503
                self._send_json(code, snap)
                return
            if norm in ("/status", "/"):
                self._send_json(200, pool.status_snapshot())
                return
            if norm == "/v1/models":
                self._send_json(200, pool.aggregated_models())
                return
            self._send_json(404, {"error": f"Unknown GET path: {self.path}"})

        def do_POST(self) -> None:
            parsed = urllib.parse.urlsplit(self.path)
            norm = normalize_api_path(parsed.path)
            if parsed.query:
                norm = f"{norm}?{parsed.query}"

            content_len = int(self.headers.get("Content-Length", "0"))
            raw_body = self.rfile.read(content_len) if content_len > 0 else b""

            # Rewrite model alias transparently if JSON payload has a "model" field.
            parsed_payload: dict[str, Any] | None = None
            target_model: str | None = None
            if raw_body:
                try:
                    p = json.loads(raw_body.decode("utf-8"))
                    if isinstance(p, dict):
                        parsed_payload = p
                        if isinstance(p.get("model"), str):
                            target_model = pool.resolve_model(p["model"])
                except Exception:
                    pass

            tried: set[str] = set()
            max_attempts = max(1, min(3, len(pool.backends)))
            last_error = "no backends configured"

            for _ in range(max_attempts):
                backend = pool.acquire_backend(exclude_ids=tried, model=target_model)
                if backend is None:
                    break
                tried.add(backend.id)
                t0 = time.monotonic()
                target_url = f"{backend.url}{norm}"
                send_body = raw_body
                if parsed_payload is not None and target_model is not None:
                    backend_model = backend.map_model(target_model)
                    if backend_model != parsed_payload.get("model"):
                        mut = dict(parsed_payload)
                        mut["model"] = backend_model
                        send_body = json.dumps(mut).encode("utf-8")
                try:
                    req = urllib.request.Request(
                        target_url,
                        data=send_body,
                        method="POST",
                        headers={
                            "Content-Type": self.headers.get("Content-Type", "application/json"),
                            "Accept": self.headers.get("Accept", "application/json"),
                        },
                    )
                    with urllib.request.urlopen(req, timeout=pool.request_timeout) as resp:
                        resp_body = resp.read()
                        elapsed_ms = (time.monotonic() - t0) * 1000.0
                        pool.release_backend(backend, elapsed_ms, ok=True)
                        self._send_raw(
                            resp.status,
                            resp_body,
                            content_type=resp.headers.get("Content-Type", "application/json"),
                            extra_headers={
                                "X-Tales-Backend": backend.id,
                                "X-Tales-Backend-Ms": f"{elapsed_ms:.1f}",
                            },
                        )
                        return
                except urllib.error.HTTPError as exc:
                    elapsed_ms = (time.monotonic() - t0) * 1000.0
                    err_body = exc.read()
                    retryable = exc.code in (502, 503, 504)
                    pool.release_backend(
                        backend,
                        elapsed_ms,
                        ok=not retryable,
                        error=f"HTTP {exc.code}",
                        trip_cooldown=retryable,
                    )
                    if retryable and len(tried) < len(pool.backends):
                        last_error = f"{backend.id}: HTTP {exc.code}"
                        print(f"[router] failover after {last_error}", file=sys.stderr, flush=True)
                        continue
                    self._send_raw(
                        exc.code,
                        err_body or json.dumps({"error": str(exc)}).encode("utf-8"),
                        content_type=exc.headers.get("Content-Type", "application/json") if exc.headers else "application/json",
                        extra_headers={"X-Tales-Backend": backend.id},
                    )
                    return
                except (urllib.error.URLError, TimeoutError, http.client.HTTPException, OSError) as exc:
                    elapsed_ms = (time.monotonic() - t0) * 1000.0
                    last_error = f"{backend.id}: {exc}"
                    pool.release_backend(backend, elapsed_ms, ok=False, error=str(exc), trip_cooldown=True)
                    print(f"[router] failover after {last_error}", file=sys.stderr, flush=True)
                    continue

            self._send_json(503, {"error": f"All Tales helper backends failed: {last_error}"})

    return HelperRouterHandler


def main() -> int:
    parser = argparse.ArgumentParser(description="Lightweight router for Tales specialist helpers")
    parser.add_argument("--host", default="0.0.0.0")
    parser.add_argument("--port", type=int, default=13310)
    parser.add_argument("--config", default=os.path.expanduser("~/.config/tales-helpers-router/backends.json"))
    args = parser.parse_args()

    cfg: dict[str, Any] = {}
    if args.config and os.path.exists(args.config):
        with open(args.config, "r", encoding="utf-8") as f:
            cfg = json.load(f)

    pool = RouterPool(cfg, config_path=args.config)
    pool.start_background_probes()

    server = ThreadingHTTPServer((args.host, args.port), make_handler(pool))
    server.daemon_threads = True

    def on_sighup(_signum: int, _frame: Any) -> None:
        pool.reload_config()

    def on_sigterm(_signum: int, _frame: Any) -> None:
        pool.stop()
        threading.Thread(target=server.shutdown, daemon=True).start()

    signal.signal(signal.SIGHUP, on_sighup)
    signal.signal(signal.SIGTERM, on_sigterm)
    signal.signal(signal.SIGINT, on_sigterm)

    print(
        f"[router] Tales helper router listening on http://{args.host}:{args.port} "
        f"with {len(pool.backends)} backends: {[b.id for b in pool.backends]}",
        flush=True,
    )
    try:
        server.serve_forever()
    finally:
        pool.stop()
        server.server_close()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
