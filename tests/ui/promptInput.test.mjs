// #12133: DOM prompt Answer form forwards empty submissions for bound inputs and escapes literal text verbatim.
import test from 'node:test';
import assert from 'node:assert/strict';
import { createDomShim } from './domShim.mjs';

async function mountLogWithPrompt(prompt) {
  createDomShim();
  const { createLog } = await import('../../src/ui/panels/log.js');
  const sent = [];
  const log = createLog((payload) => sent.push(payload), {});
  log.render({
    screen: 'play',
    log: [],
    menu: [],
    prompt,
    ask: null,
  });
  const form = log.node.querySelector('form.gb-ask-form');
  const input = form.querySelector('input.gb-ask-input');
  return { sent, form, input };
}

test('DOM Answer form forwards empty submission as bare answer for bound prompts (#12133 R12133-2)', async () => {
  const { sent, form, input } = await mountLogWithPrompt({
    text: 'How many?',
    mode: 'number',
    defaultValue: '12',
    allowCancel: true,
  });
  input.value = '   ';
  form.dispatchEvent({ type: 'submit', preventDefault() {} });
  assert.deepEqual(sent, [{ action: 'play', command: 'answer' }]);
});

test('DOM Answer form escapes quotes, backslashes, and repeated spaces for input_text (#12133 R12133-3)', async () => {
  const { sent, form, input } = await mountLogWithPrompt({
    text: 'Inscribe a name:',
    mode: 'text',
    maxLength: 20,
    allowCancel: true,
  });
  input.value = 'A "B"  C\\D';
  form.dispatchEvent({ type: 'submit', preventDefault() {} });
  assert.deepEqual(sent, [{ action: 'play', command: 'answer "A \\"B\\"  C\\\\D"' }]);
});

test('DOM Answer form preserves legacy fixed-answer prompt ignoring empty submit (#12133 R12133-2)', async () => {
  const { sent, form, input } = await mountLogWithPrompt({
    text: 'Speak the password:',
    mode: null,
    allowCancel: false,
  });
  input.value = '   ';
  form.dispatchEvent({ type: 'submit', preventDefault() {} });
  assert.deepEqual(sent, []);
});
