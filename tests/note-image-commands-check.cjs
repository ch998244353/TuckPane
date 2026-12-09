// Non-GUI tests of production command/acknowledgement functions with an in-memory editing boundary.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const file = path.join(__dirname, '../src/TuckPane/Assets/NoteEditor.html');
const script = fs.readFileSync(file, 'utf8').match(/<script\b[^>]*>([\s\S]*?)<\/script>/i)[1];
new vm.Script(script, { filename: file });
const names = ['captureEditTarget', 'validEditTarget', 'nativeImageEdit', 'rememberImageTarget',
  'hasImageSelection', 'clearsImageSelection', 'imageCommand', 'completeImageClipboard',
  'applyImageResize', 'finishImageResize', 'setLanguage', 'getState', 'normalizeFontSize', 'onEditorWheel'];
const functions = names.map(name => {
  const match = script.match(new RegExp(`(?:async )?function ${name}\\([^)]*\\) \\{[\\s\\S]*?^      \\}`, 'm'));
  assert.ok(match, `Missing production ${name}`);
  return match[0];
}).join('\n');

function fixture() {
  const calls = [], messages = [], pastes = [];
  const image = { inside: true, isConnected: true, getAttribute: () => 'data:image/png;base64,AA==' };
  const root = { inside: true };
  const range = { commonAncestorContainer: root, collapsed: true, cloneRange() { return { ...this }; },
    selectNode(node) { calls.push(['selectNode', node]); }, collapse(start) { calls.push(['collapse', start]); } };
  const selection = { rangeCount: 1, text: '', getRangeAt: () => range, toString() { return this.text; },
    removeAllRanges() {}, addRange() {} };
  const context = vm.createContext({
    documentEpoch: 1, editRevision: 0, imageRequestId: 0, imageRequests: new Map(), maximumHtmlLength: 1024,
    selectedImage: image, editor: { contains: node => node?.inside === true, innerHTML: 'body', focus() {} },
    window: { getSelection: () => selection },
    document: { execCommand(command, unused, value) { calls.push(['edit', command, value]); return true; },
      createElement: () => ({ innerHTML: '', appendChild(fragment) { this.innerHTML = fragment.html; } }) },
    serializeSafeHtml: node => node.innerHTML, selectImage() {}, alignImagesToRuledGrid() {}, positionHandles() {},
    scheduleChanged: () => calls.push(['changed']), post: payload => messages.push(payload),
    insertImageSources: async (sources, target) => pastes.push({ sources, target }),
    insertText: (text, target) => pastes.push({ text, target })
  });
  vm.runInContext(functions, context, { timeout: 1000 });
  return { context, image, range, selection, calls, messages, pastes };
}

function checkResizeFinish() {
  const { context, calls } = fixture();
  context.editor.clientWidth = 700;
  context.setSelectedImageWidth = width => { calls.push(['width', width]); return true; };
  context.cancelAnimationFrame = id => calls.push(['cancel frame', id]);
  const session = { frame: 3, pendingX: 112, startX: 92, width: 140, direction: 1 };
  context.resize = session;
  context.finishImageResize(session);
  assert.equal(context.resize, null);
  assert.equal(session.frame, 0);
  assert.deepEqual(calls, [['cancel frame', 3], ['width', 160], ['changed']],
    'Release must synchronously apply and save the last drag position even before the next frame.');
  context.applyImageResize(session);
  assert.equal(calls.length, 3, 'An old frame may not edit after release.');
}

function checkLiveLanguage() {
  const { context } = fixture();
  const generatedImage = { alt: 'Pasted image' };
  const labeledImage = { alt: 'Manually labeled image' };
  const editorAttributes = {};
  const handleAttributes = {};
  context.editor.dataset = {};
  context.editor.setAttribute = (name, value) => { editorAttributes[name] = value; };
  context.editor.querySelectorAll = () => [generatedImage, labeledImage];
  context.editor.focus = () => assert.fail('Changing language must keep the current keyboard focus.');
  context.document.documentElement = {};
  context.handles = [{ setAttribute: (name, value) => { handleAttributes[name] = value; } }];
  context.pastedImageLabel = 'Pasted image';
  context.setLanguage('输入便签内容', 'zh-CN', '粘贴的图片', '调整大小');
  assert.equal(context.editor.innerHTML, 'body');
  assert.equal(context.document.documentElement.lang, 'zh-CN');
  assert.equal(editorAttributes['aria-label'], '输入便签内容');
  assert.equal(handleAttributes['aria-label'], '调整大小');
  assert.equal(generatedImage.alt, '粘贴的图片');
  assert.equal(labeledImage.alt, 'Manually labeled image');
  const host = fs.readFileSync(path.join(__dirname, '../src/TuckPane/NoteWindow.xaml.cs'), 'utf8');
  const applyLanguage = host.match(/internal void ApplyLanguage\(\)[\s\S]*?^    \}/m)?.[0];
  assert.match(applyLanguage, /SendEditorLanguageAsync\(\)/);
  assert.doesNotMatch(applyLanguage, /SendEditorLoadAsync\(\)/);
}

function checkPortableSnapshotMessages() {
  const { context } = fixture();
  context.fontSize = 19;
  context.resize = null;
  let bodyReads = 0;
  context.serializeSafeHtml = () => { bodyReads++; return '<div>normalized view</div>'; };
  context.documentEpoch = 0;
  assert.equal(context.getState(false).fontSize, undefined, 'An incomplete load must not replace the saved font size.');
  context.documentEpoch = 1;
  assert.equal(context.getState(false).fontSize, 19);
  assert.equal(context.getState(false).html, undefined, 'Untouched display normalization must not replace stored text.');
  assert.equal(bodyReads, 0);
  context.editRevision = 1;
  assert.equal(context.getState(false).html, '<div>normalized view</div>', 'An active edit must expose the full text.');
  context.editRevision = 0;
  context.resize = { changed: true };
  assert.equal(context.getState(false).html, '<div>normalized view</div>', 'Closing during image resize must capture the current body.');
  context.resize = null;
  assert.equal(context.getState().html, '<div>normalized view</div>', 'Full diagnostic snapshots must still expose the rendered body.');
}

function checkWheelZoom() {
  const { context, messages, calls } = fixture();
  const applied = [];
  context.fontSize = 17.5;
  context.applyFontMetrics = size => { applied.push(size); context.fontSize = size; };
  const wheel = (ctrlKey, deltaX, deltaY) => {
    let prevented = false;
    context.onEditorWheel({ ctrlKey, deltaX, deltaY, preventDefault: () => { prevented = true; } });
    return prevented;
  };
  assert.equal(wheel(true, 120, 0), false, 'Ctrl+horizontal wheel must not zoom or consume normal scrolling.');
  assert.equal(wheel(false, 4, -120), false, 'Plain vertical wheel remains a scroll.');
  assert.equal(context.fontSize, 17.5);
  assert.equal(wheel(true, -120, -2), true);
  assert.equal(wheel(true, 120, 2), true);
  assert.deepEqual(applied, [18.5, 17.5], 'Existing one-step vertical zoom must work even with a mixed delta and fractional font.');
  assert.deepEqual(messages.map(message => [message.type, message.fontSize]), [['fontSize', 18.5], ['fontSize', 17.5]]);
  for (const [limit, delta] of [[48, -120], [8, 120]]) {
    context.fontSize = limit;
    for (let repeat = 0; repeat < 20; repeat++) assert.equal(wheel(true, 0, delta), true);
    assert.equal(context.fontSize, limit);
  }
  assert.equal(applied.length, 2, 'Bounded events must not relayout images.');
  assert.equal(messages.length, 2, 'Bounded events must not notify the host.');
  assert.deepEqual(calls, [], 'Font-only zoom must not force an unchanged body snapshot or invalidate a pending image paste range.');
}

(async () => {
  checkResizeFinish();
  checkLiveLanguage();
  checkPortableSnapshotMessages();
  checkWheelZoom();
  for (const ok of [false, true]) {
    const f = fixture(), token = f.context.rememberImageTarget(f.image);
    f.context.imageCommand(token, 'cut');
    assert.equal(f.calls.length, 0, 'A cut must not mutate before clipboard acknowledgement.');
    assert.equal(f.messages[0].action, 'cut');
    await f.context.completeImageClipboard({ token, ok });
    assert.equal(f.calls.filter(c => c[0] === 'edit').length, ok ? 1 : 0);
    if (ok) {
      assert.equal(f.calls.find(c => c[0] === 'edit')[1], 'delete', 'Use the native undoable deletion transaction.');
      assert.equal(f.calls.some(c => c[0] === 'collapse'), false, 'Deletion must select the entire image.');
    }
    await f.context.completeImageClipboard({ token, ok: true });
    assert.equal(f.calls.filter(c => c[0] === 'edit').length, ok ? 1 : 0, 'Duplicate acknowledgements must be ignored.');
  }
  for (const invalidate of [f => f.image.isConnected = false, f => f.context.documentEpoch++,
    f => f.image.getAttribute = () => 'changed image']) {
    const f = fixture(), token = f.context.rememberImageTarget(f.image);
    f.context.imageCommand(token, 'cut');
    invalidate(f);
    await f.context.completeImageClipboard({ token, ok: true });
    assert.equal(f.calls.length, 0, 'A stale response must not delete another image/document.');
  }
  const copy = fixture(), copyToken = copy.context.rememberImageTarget(copy.image);
  copy.context.imageCommand(copyToken, 'copy');
  await copy.context.completeImageClipboard({ token: copyToken, ok: true });
  assert.equal(copy.calls.length, 0, 'Copy must leave the document and undo history untouched.');
  const paste = fixture(), pasteToken = paste.context.rememberImageTarget(paste.image);
  paste.context.imageCommand(pasteToken, 'paste');
  const dataUrl = 'data:image/png;base64,AA==';
  await paste.context.completeImageClipboard({ token: pasteToken, ok: true, dataUrl, text: 'ignored' });
  assert.equal(paste.pastes[0].sources[0], dataUrl);
  assert.equal(paste.pastes[0].target.image, paste.image, 'Preserve the image-menu target across the host round trip.');
  paste.context.nativeImageEdit('insertHTML', '<img><br>', paste.pastes[0].target);
  assert.equal(paste.calls.find(c => c[0] === 'collapse')[1], false, 'Insert after, not over, the image.');
  assert.equal(paste.calls.find(c => c[0] === 'edit')[1], 'insertHTML');
  const text = fixture(), textToken = text.context.rememberImageTarget(text.image);
  text.context.imageCommand(textToken, 'paste');
  await text.context.completeImageClipboard({ token: textToken, ok: true, text: 'hello' });
  assert.equal(text.pastes[0].text, 'hello');
  text.selection.text = 'selected body text';
  assert.equal(text.context.hasImageSelection(), false, 'Text selection takes priority over an old image selection.');
  const full = fixture();
  assert.equal(full.context.nativeImageEdit('insertHTML', 'x'.repeat(1025), full.context.captureEditTarget(full.image)), false);
  assert.equal(full.calls.length, 0, 'Reject oversized content before editing.');
  assert.equal(full.messages[0].tooLarge, true);
  const edited = fixture(), staleRange = edited.context.captureEditTarget();
  edited.context.editRevision++;
  assert.equal(edited.context.nativeImageEdit('insertHTML', '<img>', staleRange), false,
    'A live Range relocated by a later body edit must not accept asynchronous image insertion.');
  assert.equal(edited.calls.length, 0);
  const replace = fixture();
  replace.context.editor.innerHTML = 'x'.repeat(1000);
  replace.range.collapsed = false;
  replace.range.cloneContents = () => ({ html: 'x'.repeat(900) });
  assert.equal(replace.context.nativeImageEdit('insertHTML', 'y'.repeat(100), replace.context.captureEditTarget()), true,
    'A shorter replacement must deduct selected content from the capacity check.');
  for (const key of ['ArrowLeft', 'Home', 'Enter', 'x', 'Tab'])
    assert.equal(replace.context.clearsImageSelection({ key }), true, `${key} must return subsequent edits to the body.`);
  assert.equal(replace.context.clearsImageSelection({ key: 'a', ctrlKey: true }), true);
  assert.equal(replace.context.clearsImageSelection({ key: 'ArrowLeft', ctrlKey: true }), true);
  assert.equal(replace.context.clearsImageSelection({ key: 'ArrowLeft', altKey: true }), false);
  assert.equal(replace.context.clearsImageSelection({ key: 'c', ctrlKey: true }), false);
  // Resource wiring and sanitation are inspected statically; no browser/clipboard/undo engine is run.
  assert.match(script, /editor\.addEventListener\('contextmenu'/);
  assert.match(script, /editor\.addEventListener\('cut', onCutText\)/);
  assert.doesNotMatch(script.match(/function cleanHtml\(html\)[\s\S]*?^      \}/m)[0], /data-selected|imageRequests/);
  console.log('PASS note-image-commands: clipboard acknowledgements, stale targets, image/text paste, native edit commands, size guard, last resize position and live language labels. No native UI automation.');
})().catch(error => { console.error(error); process.exitCode = 1; });
