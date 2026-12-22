// Builds and runs this workspace's game on the Tales commit its tales.json
// records ("tales": { "repository", "commit" }), with the workspace's modules served.
// Written by `tales workspace pair`; the Tales docs (docs/authoring-workspaces.md) say more.
//
//   node tales.mjs sync              fetch Tales at the recorded commit into .tales/rusty-tales and `rusty install` its Engine pair
//   node tales.mjs dev [args]        rusty dev on the Tales Game, serving this workspace (`dev start --label me`, `dev stop`)
//   node tales.mjs build [args]      rusty build on the same (`build --aot`)
//   node tales.mjs tales [args]      the tales CLI at that commit (`tales module validate modules/x`, `tales play ...`)
//   node tales.mjs pin               record the commit TALES_SOURCE is at as the pair
//
// TALES_BAKE=1 also bakes in the native C# domains of this workspace's modules
// (shelved; `tales schema native`).
//
// TALES_SOURCE=<rusty-tales checkout> uses that checkout as it is instead of
// .tales/rusty-tales, for changing Tales and this workspace together; `pin`
// then records its commit once the pair works (push that commit first).
import { spawnSync } from "node:child_process";
import { existsSync, readFileSync, writeFileSync } from "node:fs";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const root = dirname(fileURLToPath(import.meta.url));
const manifestPath = join(root, "tales.json");
const manifest = JSON.parse(readFileSync(manifestPath, "utf8"));
const pairing = manifest.tales;
const windows = process.platform === "win32";

function fail(message) {
  console.error(`tales.mjs: ${message}`);
  process.exit(1);
}

function run(command, args, options = {}) {
  const result = spawnSync(command, args, { stdio: "inherit", shell: windows, ...options });
  if (result.error) {
    fail(`could not run ${command}: ${result.error.message}`);
  }

  return result.status ?? 1;
}

function read(command, args, cwd) {
  const result = spawnSync(command, args, { cwd, encoding: "utf8", shell: windows });
  return result.status === 0 ? result.stdout.trim() : null;
}

if (!pairing?.repository || !pairing?.commit) {
  fail(`${manifestPath} records no "tales": { "repository", "commit" }. Run \`tales workspace pair ${root}\` from a Tales checkout.`);
}

const source = process.env.TALES_SOURCE ? resolve(process.env.TALES_SOURCE) : null;
const tales = source ?? join(root, ".tales", "rusty-tales");
const game = join(tales, "src", "RustyTales.Game", "RustyTales.Game.csproj");
const cli = join(tales, "src", "RustyTales.Cli", "RustyTales.Cli.csproj");
const env = { ...process.env, TALES_WORKSPACES: root };

function sync() {
  if (source) {
    const head = read("git", ["rev-parse", "HEAD"], tales);
    if (head !== pairing.commit) {
      console.error(`tales.mjs: TALES_SOURCE ${tales} is at ${head}; tales.json records ${pairing.commit}. Run \`node tales.mjs pin\` once this pair works.`);
    }

    return;
  }

  let cloned = false;
  if (!existsSync(tales)) {
    const repository = /^[a-z]+:\/\//i.test(pairing.repository) || pairing.repository.includes("@") ? pairing.repository : resolve(root, pairing.repository);
    if (run("git", ["clone", "--no-checkout", repository, tales]) !== 0) {
      fail(`could not clone ${repository}.`);
    }

    cloned = true;
  }

  if (cloned || read("git", ["rev-parse", "HEAD"], tales) !== pairing.commit) {
    if (read("git", ["cat-file", "-e", `${pairing.commit}^{commit}`], tales) === null
      && run("git", ["fetch", "origin", pairing.commit], { cwd: tales }) !== 0) {
      fail(`could not fetch ${pairing.commit} from ${pairing.repository}; is it pushed?`);
    }

    if (run("git", ["checkout", "--detach", pairing.commit], { cwd: tales }) !== 0) {
      fail(`could not check out ${pairing.commit} in ${tales}.`);
    }

    if (run("rusty", ["install"], { cwd: tales }) !== 0) {
      fail(`could not install the Engine pair Tales ${pairing.commit} pins.`);
    }
  }
}

function devArgs(rest) {
  if (rest.includes("--project")) {
    return ["dev", ...rest];
  }

  const [first, second] = rest;
  if (["list", "keep", "prune"].includes(first) || (first === "stop" && second && !second.startsWith("-"))) {
    return ["dev", ...rest];
  }

  if (["start", "status", "stop"].includes(first)) {
    return ["dev", first, "--project", game, ...rest.slice(1)];
  }

  return ["dev", "--project", game, ...rest];
}

const [command = "help", ...rest] = process.argv.slice(2);
switch (command) {
  case "sync":
    sync();
    break;
  case "dev":
    sync();
    process.exit(run("rusty", devArgs(rest), { env }));
    break;
  case "build":
    sync();
    process.exit(run("rusty", rest.includes("--project") ? ["build", ...rest] : ["build", "--project", game, ...rest], { env }));
    break;
  case "tales":
    sync();
    process.exit(run("dotnet", ["run", "--project", cli, "-v", "q", "--", ...rest], { env }));
    break;
  case "pin": {
    if (!source) {
      fail("pin records the commit TALES_SOURCE is at; set TALES_SOURCE to the Tales checkout you built and checked with.");
    }

    const head = read("git", ["rev-parse", "HEAD"], tales);
    if (!head) {
      fail(`${tales} is not a git checkout.`);
    }

    manifest.tales = { ...pairing, commit: head };
    writeFileSync(manifestPath, `${JSON.stringify(manifest, null, 2)}\n`);
    console.log(`tales.json now records Tales ${head}.`);
    break;
  }
  default:
    console.log("usage: node tales.mjs sync | dev [rusty dev args] | build [rusty build args] | tales [tales args] | pin");
    process.exit(command === "help" ? 0 : 2);
}
