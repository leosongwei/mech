import test from 'node:test';
import assert from 'node:assert/strict';

import { noLockFeedback } from '../../../frontend/src/app/systems/feedback.js';

// The tier of each arm, as the server ships it to the client (`Defs.WEAPONS`):
// 0 cannot be locked, 1 needs a lock before it fires, 2 fires with or without one.
const WEAPONS = [
  null,
  { kind: 'bullet', lock: 0 },
  { kind: 'saclos', lock: 1 },
  { kind: 'top', lock: 1 },
  { kind: 'drone', lock: 2 },
];

// An app just far enough for the refusal: the two arms, whose weapons they hold,
// the meta's lock, and the two ways it can speak (a message and the tone).
function rig(arms, lock = -1) {
  const app = {
    input: { fireL: arms[0] ? 1 : 0, fireR: arms[1] ? 1 : 0 },
    defs: { weapons: WEAPONS },
    net: { meta: { lock_target: lock } },
    denyTimer: 0,
    messages: [],
    denials: 0,
    message(text) { this.messages.push(text); },
    audio: { denied() { app.denials += 1; } },
  };
  const own = { weapon: [arms[0] || 1, arms[1] || 1], hp: [1, 1, 1, 1] };
  return { app, own };
}

test('a loitering munition pulls on an empty cross without a word', () => {
  const { app, own } = rig([4, 1]);
  noLockFeedback(app, own, 1 / 60);
  assert.deepEqual(app.messages, []);
  assert.equal(app.denials, 0);
  assert.ok(app.denyTimer <= 0, 'nothing was refused, so nothing was timed');
});

test('the top-attack missile still names its seeker', () => {
  const { app, own } = rig([3, 1]);
  noLockFeedback(app, own, 1 / 60);
  assert.deepEqual(app.messages, ['NO LOCK - IR SEEKER HAS NO TARGET']);
  assert.equal(app.denials, 1);
});

test('the beam rider names the laser', () => {
  const { app, own } = rig([1, 2]);
  noLockFeedback(app, own, 1 / 60);
  assert.deepEqual(app.messages, ['NO LOCK - LASER HAS NO TARGET']);
  assert.equal(app.denials, 1);
});

test('a refusal is rate limited, and only the refusing arm sets the clock', () => {
  const { app, own } = rig([4, 2]);
  noLockFeedback(app, own, 1 / 60);
  assert.equal(app.messages.length, 1, 'the laser arm speaks, the drone arm does not');
  noLockFeedback(app, own, 0.5);
  assert.equal(app.messages.length, 1, 'inside the 0.7 s the refusal is silent');
  noLockFeedback(app, own, 0.3);
  assert.equal(app.messages.length, 2, 'past it the empty trigger is reported again');
});

test('a held lock and an unguided arm both stay silent', () => {
  const held = rig([3, 2], 7);
  noLockFeedback(held.app, held.own, 1 / 60);
  assert.deepEqual(held.app.messages, []);

  const unguided = rig([1, 1]);
  noLockFeedback(unguided.app, unguided.own, 1 / 60);
  assert.deepEqual(unguided.app.messages, []);
  assert.equal(unguided.app.denials, 0);
});
