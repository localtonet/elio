import { dotnet } from './_framework/dotnet.js';

// Nothing to say means the window is there, and the logo makes way for it. Something to say means it is not.
globalThis.elioSay = text => {
  const splash = document.getElementById('splash');
  document.getElementById('said').textContent = text;
  splash.classList.toggle('said', !!text);
  splash.hidden = !text;
};

// Whether the keyboard is likely a Mac's or an iPad's, where Command is what Ctrl is elsewhere.
globalThis.elioOnApple = () => /^(mac|iphone|ipad|ipod|ios)/i.test(navigator.userAgentData?.platform || navigator.platform);

// What is downloaded from a server is handed to the browser to keep, as any other download is.
globalThis.elioSave = (name, content) => {
  const address = URL.createObjectURL(new Blob([content.slice()]));
  const link = document.createElement('a');
  link.href = address;
  link.download = name;
  link.click();
  setTimeout(() => URL.revokeObjectURL(address), 60000);
};

// Chrome makes the page smaller for a phone's keyboard, as index.html asks it to. Safari lays the keyboard over the
// page instead, so there the window is ended where the keyboard begins.
const makeRoom = () => {
  const covered = innerHeight - visualViewport.height - visualViewport.offsetTop;
  document.getElementById('out').style.bottom = Math.max(0, covered) + 'px';
};
globalThis.visualViewport?.addEventListener('resize', makeRoom);
globalThis.visualViewport?.addEventListener('scroll', makeRoom);

// Text that comes neither from a key nor from a word being put together: an emoji panel, dictation, the digits and
// signs of some phone keyboards. Avalonia does not listen for it, so it is handed on as a word that is finished at once.
addEventListener('input', e => {
  if (e.inputType !== 'insertText' || e.isComposing || !e.data || !e.target.classList.contains('avalonia-input-element')) return;
  e.target.dispatchEvent(new CompositionEvent('compositionstart', { bubbles: true }));
  e.target.dispatchEvent(new CompositionEvent('compositionend', { bubbles: true, data: e.data }));
});

try {
  const downloaded = (loaded, total) => {
    const bar = document.getElementById('bar');
    bar.classList.add('known');
    bar.firstElementChild.style.width = Math.round(100 * loaded / total) + '%';
  };
  const runtime = await dotnet.withDiagnosticTracing(false).withModuleConfig({ onDownloadResourceProgress: downloaded }).create();
  await runtime.runMain(runtime.getConfig().mainAssemblyName, [globalThis.location.href, String(globalThis.innerWidth)]);
} catch (error) {
  console.error(error);
  globalThis.elioSay('Elio could not start: ' + error);
}
