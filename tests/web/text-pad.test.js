'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const {test} = require('node:test');

const source = fs.readFileSync(path.join(__dirname, '../../web/app.js'), 'utf8');
const start = source.indexOf('function openTextPad(');
const end = source.indexOf('function openNumericPad(', start);
assert.ok(start >= 0 && end > start, 'text pad function is present');

class Element {
  constructor(tag = 'div') {
    this.tag = tag;
    this.listeners = {};
    this.children = [];
    this.attributes = {};
    this.value = '';
    this.selectionStart = 0;
    this.selectionEnd = 0;
    this.maxLength = 128;
    this.isConnected = true;
    this.dataset = {};
  }
  addEventListener(type, listener, capture = false) {
    (this.listeners[type] ??= []).push({listener, capture: !!capture});
  }
  emit(type, options = {}) {
    const e = {type, target: this, defaultPrevented: false, stopped: false,
      preventDefault() { this.defaultPrevented = true; },
      stopImmediatePropagation() { this.stopped = true; }, ...options};
    const dialog = this.dialog || this;
    for (const item of dialog.listeners[type] || []) {
      if (item.capture) item.listener(e);
      if (e.stopped) return e;
    }
    if (dialog !== this) for (const item of this.listeners[type] || []) {
      item.listener(e);
      if (e.stopped) return e;
    }
    if (this['on' + type]) this['on' + type](e);
    if (dialog === this) for (const item of dialog.listeners[type] || []) {
      if (!item.capture) item.listener(e);
      if (e.stopped) return e;
    }
    if (dialog !== this) for (const item of dialog.listeners[type] || []) {
      if (!item.capture) item.listener(e);
      if (e.stopped) return e;
    }
    return e;
  }
  closest(selector) { return selector === 'button' && this.tag === 'button' ? this : null; }
  setAttribute(name, value) { this.attributes[name] = value; }
  appendChild(child) { this.children.push(child); child.dialog = this.dialog || this; }
  replaceChildren() { this.children = []; }
  focus() { this.focused = true; }
  setSelectionRange(start, end) { this.selectionStart = start; this.selectionEnd = end; }
  dispatchEvent(event) { (this.events ??= []).push(event.type); }
  remove() { this.removed = true; }
  close() { this.open = false; this.emit('close'); }
}

function createHarness(targetOptions = {}, options = {}) {
  const elements = new Map();
  const dialog = new Element('dialog');
  for (const selector of ['.text-pad-value', 'h2', 'form', '.text-pad-digits',
    '.text-pad-letters.row-one', '.text-pad-letters.row-two', '.text-pad-letters.row-three',
    ...['system', 'shift', 'space', 'backspace', 'clear', 'cancel'].map(x => `[data-text-action=${x}]`)]) {
    const el = new Element(selector.includes('action=') ? 'button' : 'div');
    el.dialog = dialog;
    elements.set(selector, el);
  }
  const form = elements.get('form');
  form.requestSubmit = () => form.emit('submit');
  dialog.querySelector = selector => elements.get(selector);
  let shows = 0;
  const document = {
    querySelector: () => null,
    createElement: tag => tag === 'dialog' ? dialog : new Element(tag),
    body: {appendChild() {}}
  };
  const context = {document, navigator: {virtualKeyboard: {show() { shows++; }}},
    openAppDialog(d) { d.open = true; }, Event: class { constructor(type) { this.type = type; } }};
  vm.runInNewContext(source.slice(start, end), context);
  const target = Object.assign(new Element('input'), {id: 'editor-name', type: 'text', value: '原文字', maxLength: 128}, targetOptions);
  context.openTextPad(target, '测试', options);
  return {dialog, target, elements, input: elements.get('.text-pad-value'), form, get shows() { return shows; }};
}

function action(h, name) { return h.elements.get(`[data-text-action=${name}]`); }
function key(h, character) { return h.elements.get('.text-pad-digits').children.find(button => button.textContent === character); }

test('system input entry enables IME without changing selected text', () => {
  const h = createHarness();
  assert.match(h.dialog.innerHTML, /中文 \/ 系统键盘/);
  h.input.setSelectionRange(1, 2);
  assert.equal(action(h, 'system').emit('pointerdown').defaultPrevented, true);
  action(h, 'system').emit('click');
  assert.equal(h.input.inputMode, 'text');
  assert.equal(h.input.lang, 'zh-CN');
  assert.equal(h.shows, 1);
  assert.deepEqual([h.input.selectionStart, h.input.selectionEnd], [1, 2]);
  assert.equal(h.input.value, '原文字');
  const enabled = createHarness({}, {systemInput: true});
  assert.equal(enabled.input.inputMode, 'text');
  assert.equal(enabled.shows, 1);
});

test('both directory fields expose path symbols, ordinary text does not', () => {
  for (const id of ['curve-storage-path', 'archive-folder-input']) {
    const h = createHarness({id});
    assert.equal(h.input.maxLength, 2048);
    for (const symbol of ['/', '.', ':', '\\']) assert.ok(key(h, symbol), `${id}: ${symbol}`);
    h.input.setSelectionRange(1, 2);
    key(h, '\\').emit('click');
    assert.equal(h.input.value, '原\\字');
    assert.deepEqual([h.input.selectionStart, h.input.selectionEnd], [2, 2]);
  }
  assert.equal(key(createHarness(), '/'), undefined);
});

test('composition blocks buttons and submit without modifying text or selection', () => {
  const h = createHarness();
  h.input.value = '正在输入';
  h.input.setSelectionRange(1, 3);
  h.input.emit('compositionstart');
  for (const button of [key(h, '1'), ...['system', 'shift', 'space', 'backspace', 'clear', 'cancel'].map(x => action(h, x))]) {
    assert.equal(button.emit('pointerdown').defaultPrevented, true);
    assert.equal(button.emit('click').defaultPrevented, true);
  }
  assert.equal(h.form.emit('submit').defaultPrevented, true);
  assert.equal(h.dialog.emit('cancel').defaultPrevented, true);
  assert.equal(h.dialog.open, true);
  assert.equal(h.input.value, '正在输入');
  assert.deepEqual([h.input.selectionStart, h.input.selectionEnd], [1, 3]);
  assert.equal(h.target.value, '原文字');
  h.input.emit('compositionend');
  h.form.emit('submit');
  assert.equal(h.target.value, '正在输入');
  assert.deepEqual(h.target.events, ['input', 'change']);
});

test('password and serial keyboard behavior remains available', () => {
  const password = createHarness({type: 'password'});
  assert.equal(password.input.type, 'password');
  action(password, 'space').emit('click');
  assert.equal(password.input.value, '原文字 ');
  action(password, 'backspace').emit('click');
  assert.equal(password.input.value, '原文字');
  action(password, 'clear').emit('click');
  assert.equal(password.input.value, '');
  const serial = createHarness({id: 'editor-serial'});
  serial.input.emit('compositionstart');
  serial.input.emit('keydown', {key: 'Enter', isComposing: false});
  assert.equal(serial.dialog.open, true);
  serial.input.emit('compositionend');
  serial.input.emit('keydown', {key: 'Enter', isComposing: false});
  assert.equal(serial.dialog.open, false);
});
