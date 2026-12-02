import assert from 'node:assert/strict';
import { test } from 'node:test';
import { nearestPlace, parsePlace, videoBox } from './videoPlace';

// An unfolded Fold: about 1.1 times taller than wide
const W = 792;
const H = 876;

test('a landscape screen leaves the player alone', () => {
  assert.equal(videoBox(1920, 1080, 16 / 9, 'top'), null);
  assert.equal(videoBox(1280, 800, 16 / 9, 'bottom'), null);
});

test('in the middle the picture is centered and the controls stay over it', () => {
  const b = videoBox(W, H, 16 / 9, 'middle')!;
  assert.equal(b.height, 446);
  assert.equal(b.top, 215);
  assert.equal(b.docked, false);
});

test('at the top the controls fill the space below the picture', () => {
  const b = videoBox(W, H, 16 / 9, 'top')!;
  assert.deepEqual([b.top, b.docked, b.dockTop, b.dockHeight], [0, true, 446, 430]);
});

test('at the bottom the controls fill the space above it', () => {
  const b = videoBox(W, H, 16 / 9, 'bottom')!;
  assert.deepEqual([b.top, b.docked, b.dockTop, b.dockHeight], [430, true, 0, 430]);
});

test('a wide movie (2.39:1) gets a shorter box and more free space', () => {
  const b = videoBox(W, H, 2.39, 'top')!;
  assert.equal(b.height, 331);
  assert.equal(b.dockHeight, 545);
});

test('dragging follows the finger, stays on screen and snaps to the closest spot', () => {
  const b = videoBox(W, H, 16 / 9, 'middle', { drag: 9999 })!;
  assert.equal(b.top, 430);
  assert.equal(b.docked, false);
  assert.equal(videoBox(W, H, 16 / 9, 'middle', { drag: -50 })!.top, 0);
  assert.equal(nearestPlace(40, 430), 'top');
  assert.equal(nearestPlace(200, 430), 'middle');
  assert.equal(nearestPlace(400, 430), 'bottom');
});

test('half-folded: picture on the top half, controls on the bottom half', () => {
  const b = videoBox(H, W, 16 / 9, 'bottom', { fold: 396 })!;
  assert.equal(b.docked, true);
  assert.equal(b.dockTop, 396);
  assert.equal(b.dockHeight, W - 396);
  assert.ok(b.top + b.height <= 396);
});

test('fill covers the whole screen', () => {
  const b = videoBox(W, H, 16 / 9, 'top', { fill: true })!;
  assert.deepEqual([b.top, b.height, b.cover, b.docked], [0, H, true, false]);
});

test('a saved spot is read back safely', () => {
  assert.equal(parsePlace('top'), 'top');
  assert.equal(parsePlace('sideways'), 'middle');
  assert.equal(parsePlace(null), 'middle');
});
