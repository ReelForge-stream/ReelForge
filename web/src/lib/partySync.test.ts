import assert from 'node:assert/strict';
import { test } from 'node:test';
import { describeEvent, inviteLink, isHomeOnly, syncStep, targetSeconds, TICKS } from './partySync';

test('a playing party moves on with the clock; a paused one stays put', () => {
  const s = { Playing: true, PositionTicks: 60 * TICKS, UpdatedMs: 1_000_000 };
  assert.equal(targetSeconds(s, 1_002_500), 62.5);
  assert.equal(targetSeconds({ ...s, Playing: false }, 1_002_500), 60);
  // A clock a hair behind the update never goes backwards
  assert.equal(targetSeconds(s, 999_900), 60);
});

test('in sync: carry on at normal speed', () => {
  assert.deepEqual(syncStep(100.03, 100, true, false), { rate: 1 });
});

test('a little behind: speed up slightly; a little ahead: slow down', () => {
  const behind = syncStep(99.6, 100, true, false);
  assert.equal(behind.seek, undefined);
  assert.ok(behind.rate > 1 && behind.rate <= 1.08);
  const ahead = syncStep(100.5, 100, true, false);
  assert.ok(ahead.rate < 1 && ahead.rate >= 0.92);
});

test('far off: jump to where everyone is', () => {
  assert.equal(syncStep(40, 100, true, false).seek, 100);
  // Paused, even a small visible difference is fixed
  assert.equal(syncStep(100.5, 100, false, true).seek, 100);
});

test('follows play and pause', () => {
  assert.equal(syncStep(100, 100, true, true).play, true);
  assert.equal(syncStep(100, 100, false, false).pause, true);
});

test('says who did what', () => {
  const t = (s: number) => `${Math.floor(s / 60)}:${String(Math.floor(s % 60)).padStart(2, '0')}`;
  const base = { Seq: 1, ByUserId: 'u', AtMs: 0 };
  assert.equal(describeEvent({ ...base, Type: 'state', By: 'Alex', Playing: false, PositionTicks: 754 * TICKS }, t), 'Alex paused at 12:34');
  assert.equal(describeEvent({ ...base, Type: 'state', By: 'Alex', Playing: true }, t), 'Alex pressed play');
  assert.equal(describeEvent({ ...base, Type: 'join', By: 'Sam' }, t), 'Sam joined');
  assert.equal(describeEvent({ ...base, Type: 'chat', By: 'Sam', Text: 'hi' }, t), null);
});

test('invite links use the internet address when the page was opened at home', () => {
  assert.equal(inviteLink('ABC234', 'http://192.168.1.10:8096'), 'http://192.168.1.10:8096/reelforge/party/ABC234');
  assert.equal(inviteLink('ABC234', 'http://192.168.1.10:8096', 'https://home.reelforge.stream/'), 'https://home.reelforge.stream/reelforge/party/ABC234');
  assert.ok(isHomeOnly('http://192.168.1.10:8096'));
  assert.ok(isHomeOnly('http://localhost:8096'));
  assert.ok(isHomeOnly('http://172.20.0.5'));
  assert.ok(!isHomeOnly('https://home.reelforge.stream'));
  assert.ok(!isHomeOnly('http://172.40.0.5'));
});
