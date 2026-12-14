#!/usr/bin/env bash
# Manage an isolated, pinned git worktree for Rusty Tales playtest & eval runs
# so active development on `main` (file watchers, `dotnet build`, rules/module edits)
# never interrupts running games or drifts benchmark baselines.
#
# Usage:
#   scripts/playtest-env.sh init [ref]          # Create ../rusty-tales-playtest pinned at ref (default: HEAD)
#   scripts/playtest-env.sh status              # Show pinned commit, build status, and active live instances
#   scripts/playtest-env.sh sync [ref] [--force]# Roll the pin forward (blocks if live instances are active)
#
# Environment:
#   TALES_PLAYTEST_DIR  Override worktree path (default: <repo>/../rusty-tales-playtest)

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
MAIN_REPO="$(cd "${SCRIPT_DIR}/.." && pwd)"
PLAYTEST_DIR="${TALES_PLAYTEST_DIR:-$(dirname "${MAIN_REPO}")/rusty-tales-playtest}"

usage() {
  cat >&2 <<'EOF'
Usage:
  scripts/playtest-env.sh init [ref]
  scripts/playtest-env.sh status
  scripts/playtest-env.sh sync [ref] [--force]
EOF
}

check_active_instances() {
  local tales_bin="${PLAYTEST_DIR}/src/RustyTales.Cli/bin/Debug/net10.0/tales"
  if [[ ! -x "${tales_bin}" ]]; then
    return 0
  fi
  local json
  json="$("${tales_bin}" live list --json 2>/dev/null || true)"
  if [[ -z "${json}" ]]; then
    return 0
  fi
  # Check if any instance is registered under this playtest worktree (or any eval-* instance).
  node -e '
    const raw = process.argv[1];
    const dir = process.argv[2];
    try {
      const parsed = JSON.parse(raw);
      const list = Array.isArray(parsed) ? parsed : Array.isArray(parsed.instances) ? parsed.instances : [];
      const blocking = list.filter((it) => {
        const name = String(it?.instance || it?.name || "");
        const cwd = String(it?.cwd || it?.project || it?.workspace || "");
        return cwd.startsWith(dir) || name.startsWith("eval-") || name.startsWith("playtest-");
      });
      if (blocking.length > 0) {
        console.error("Active playtest/eval instances detected:");
        for (const b of blocking) console.error("  -", JSON.stringify(b));
        process.exit(1);
      }
    } catch {
      // Ignore unparseable output
    }
  ' "${json}" "${PLAYTEST_DIR}"
}

build_playtest_env() {
  local run_install="${1:-1}"
  if [[ "${run_install}" == "1" ]]; then
    echo "[playtest-env] checking pinned Rusty Engine pair via rusty install..."
    (cd "${PLAYTEST_DIR}" && rusty install)
  fi
  echo "[playtest-env] building isolated RustyTales.Cli..."
  (cd "${PLAYTEST_DIR}" && dotnet build src/RustyTales.Cli/RustyTales.Cli.csproj -nologo)
}

cmd_init() {
  local ref="${1:-HEAD}"
  local sha
  sha="$(git -C "${MAIN_REPO}" rev-parse --verify "${ref}^{commit}")"

  if [[ -d "${PLAYTEST_DIR}" ]]; then
    echo "[playtest-env] worktree already exists at ${PLAYTEST_DIR}" >&2
    cmd_status
    exit 0
  fi

  echo "[playtest-env] creating detached worktree at ${PLAYTEST_DIR} -> ${sha:0:12}"
  git -C "${MAIN_REPO}" worktree add --detach "${PLAYTEST_DIR}" "${sha}"
  build_playtest_env 1
  echo "[playtest-env] ready! Run isolated evals with:"
  echo "  node ${PLAYTEST_DIR}/scripts/tales-eval.ts run --suite ${PLAYTEST_DIR}/scripts/eval-suites/heldout-eval.json"
}

cmd_status() {
  if [[ ! -d "${PLAYTEST_DIR}" ]]; then
    echo "Playtest worktree: NOT INITIALIZED (${PLAYTEST_DIR})"
    echo "Run: scripts/playtest-env.sh init"
    return 0
  fi
  local sha subject dirty engine_pin tales_bin
  sha="$(git -C "${PLAYTEST_DIR}" rev-parse --short=12 HEAD)"
  subject="$(git -C "${PLAYTEST_DIR}" log -1 --format=%s HEAD)"
  dirty="$(git -C "${PLAYTEST_DIR}" status --porcelain | wc -l | tr -d ' ')"
  engine_pin="$(grep -oP '<RustyEnginePackageVersion>\K[^<]+' "${PLAYTEST_DIR}/Directory.Build.props" 2>/dev/null || echo "unknown")"
  tales_bin="${PLAYTEST_DIR}/src/RustyTales.Cli/bin/Debug/net10.0/tales"

  echo "Playtest worktree : ${PLAYTEST_DIR}"
  echo "Pinned commit     : ${sha} (${subject})"
  echo "Engine pin        : ${engine_pin}"
  echo "Dirty files       : ${dirty}"
  echo "CLI binary        : $([[ -x "${tales_bin}" ]] && echo "BUILT (${tales_bin})" || echo "NOT BUILT")"
  if [[ -x "${tales_bin}" ]]; then
    echo "Live instances    :"
    "${tales_bin}" live list 2>/dev/null | sed 's/^/  /' || true
  fi
}

cmd_sync() {
  local ref=""
  local force=0
  for arg in "$@"; do
    if [[ "${arg}" == "--force" ]]; then
      force=1
    elif [[ -z "${ref}" ]]; then
      ref="${arg}"
    else
      echo "Unexpected argument: ${arg}" >&2
      usage
      exit 2
    fi
  done
  ref="${ref:-HEAD}"

  if [[ ! -d "${PLAYTEST_DIR}" ]]; then
    cmd_init "${ref}"
    return 0
  fi

  if [[ "${force}" != "1" ]]; then
    if ! check_active_instances; then
      echo "[playtest-env] refusing to sync while active playtest/eval instances are running (pass --force to override)." >&2
      exit 1
    fi
  fi

  local old_props new_props target_sha
  old_props="$(sha256sum "${PLAYTEST_DIR}/Directory.Build.props" 2>/dev/null | awk '{print $1}' || true)"
  target_sha="$(git -C "${MAIN_REPO}" rev-parse --verify "${ref}^{commit}")"

  echo "[playtest-env] rolling ${PLAYTEST_DIR} to ${target_sha:0:12}..."
  git -C "${PLAYTEST_DIR}" checkout --detach "${target_sha}"

  new_props="$(sha256sum "${PLAYTEST_DIR}/Directory.Build.props" 2>/dev/null | awk '{print $1}' || true)"
  local need_install=0
  if [[ "${old_props}" != "${new_props}" ]]; then
    need_install=1
  fi

  build_playtest_env "${need_install}"
  cmd_status
}

subcmd="${1:-status}"
shift || true

case "${subcmd}" in
  init) cmd_init "$@" ;;
  status) cmd_status "$@" ;;
  sync) cmd_sync "$@" ;;
  -h|--help|help) usage ;;
  *)
    echo "Unknown subcommand: ${subcmd}" >&2
    usage
    exit 2
    ;;
esac
