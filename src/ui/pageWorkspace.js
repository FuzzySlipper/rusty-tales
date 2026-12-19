/**
 * A browser playtest page plays a workspace edited after the page was built:
 * `tales workspace pack <workspace> --out <page>/workspace` packs the changed
 * modules into a folder of the page's site with a list (workspace.json), and
 * `talesWorkspace.reload('workspace/')` in the page installs what the list
 * names (the Engine's rustyContent) and runs `tales.reload` (rustyDebug), which
 * reopens them in place of the built-in copies. No page reload is needed; a
 * `tales.start <campaign> <seed>` then plays the edited campaign.
 *
 * Only a playtest page (`rusty build --web --live-debug`) has rustyContent and
 * rustyDebug. Elsewhere, including a desktop window, this installs nothing.
 */
export function installPageWorkspace(target = globalThis) {
  if (!target?.document || target.talesWorkspace) {
    return;
  }

  target.talesWorkspace = {
    async reload(base = 'workspace/') {
      const { rustyContent, rustyDebug } = target;
      if (!rustyContent || !rustyDebug) {
        throw new Error('talesWorkspace.reload needs a playtest page: build it with `rusty build --web <dir> --live-debug`.');
      }

      const folder = new URL(base, target.document.baseURI);
      const response = await fetch(new URL('workspace.json', folder), { cache: 'no-store' });
      if (!response.ok) {
        throw new Error(`No workspace.json at ${folder}: run \`tales workspace pack <workspace> --out <that folder>\` first (${response.status}).`);
      }

      const list = await response.json();
      const started = performance.now();
      // The packed modules the workspace requires (its deps), then its own modules and the list.
      const files = [...(list.dependencies ?? []), ...(list.modules ?? [])];
      for (const file of [...files, 'workspace.json']) {
        await rustyContent.install(new URL(file, folder).href);
      }

      const result = await rustyDebug.execute('tales.reload');
      return { ...result, installed: files, notes: list.notes ?? [], milliseconds: Math.round(performance.now() - started) };
    },
  };
}
