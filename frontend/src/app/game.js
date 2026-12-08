// The client's shell: it owns the modules, keeps the frame's state, and delegates
// every job it used to do itself.
//
// What is left here is the composition - who exists, what the frame calls, and the
// handful of doors the rest of the client reaches through (`ownEntity`,
// `sightEye`, `message`, the panel actions).  The aiming, the receiver, the rings,
// the camera, the panels and the boot page all live in `app/` beside this file, and
// the rendering, the world data, the wire and the audio are below it.

import { GameAudio } from '../audio/index.js';
import { Perf } from './perf.js';
import { emptyDraft } from '../shop.js';
import { HUD } from '../hud/index.js';
import { Input } from '../input/index.js';
import { Net } from '../net/index.js';
import { Particles } from '../fx/particles.js';
import { Renderer } from '../render/index.js';
import { newShowcase, showcase } from '../scene/showcase.js';
import { KILL_LIFE_S, MONEY_POP_S, MSG_LIFE_S } from '../core/config.js';
import { boot, start } from './boot.js';
import { frame } from './frame.js';
import { hudClick, onUiClick } from './panels.js';
import { hudstate } from './hudstate.js';
import { buy, closeShop, confirmShop, shopClick, shopCfg, toggleShop } from './systems/shop.js';
import { savedAssist, savedQuality, savedRing, closeSettings, settingsClick, toggleAssist, toggleSettings } from './systems/settings.js';
import { Aim } from './systems/aim.js';
import { camera } from './systems/camera.js';
import { Lead } from './systems/lead.js';
import { Beliefs } from './systems/belief.js';
import { Rwr } from './systems/rwr.js';

// Metres from the muzzle to where the round went off, as a kill line prints it:
// kilometres, two decimals inside one so a close shot never reads `0.0 km`.
function kmText(d) {
  return `${(d / 1000).toFixed(d < 1000 ? 2 : 1)} km`;
}

export class Game {
  constructor() {
    this.glCanvas = document.getElementById('gl');
    this.hudCanvas = document.getElementById('hud');
    this.bootEl = document.getElementById('boot');
    this.errEl = document.getElementById('err');
    this.net = new Net((location.protocol === 'https:' ? 'wss://' : 'ws://') + location.host + '/ws');
    this.input = new Input(this.glCanvas);
    this.audio = new GameAudio();
    this.quality = savedQuality();  // impact effects: blended, or opaque dithered
    this.renderer = new Renderer(this.glCanvas);
    this.renderer.quality = this.quality;
    this.hud = new HUD(this.hudCanvas);
    this.particles = new Particles();
    this.flashes = new Map();       // muzzle flash per hull, `{t, arm}`
    this.map = null;
    this.defs = { weapons: {}, units: {}, mech: { muzzles: {} } };
    this.init = null;               // the server's init payload
    this.buyable = [];
    this.rearm = null;
    this.playerFaction = -1;
    this.messages = [];             // the notice stack, oldest first
    this.moneyPops = [];            // `+$N` payouts, drawn beside the money readout
    this.hitFlash = 0;
    this.shake = 0;
    this.sendAcc = 0;
    this.fps = 60;
    this.perf = new Perf();
    this.lastHpSum = -1;
    this.crosshairs = [null, null];
    this.leads = [];                // target boxes and pre-aim rings, projected
    this.helpOpen = false;
    this.started = false;
    this.ready = false;
    this.winner = -1;
    this.deathSpot = null;          // where the pilot's hull was last seen alive
    this.freecam = null;            // the console's free camera (`freeCam`), null = cockpit
    this.showcase = newShowcase();  // models the console puts on show (`show`)
    this.zoom = 1;                  // smoothed, drives the field of view
    this.zoomIdx = 0;               // optics step selected with the wheel
    this.zeroRange = 1000;          // sight setting in metres (CTRL+wheel)
    this.range = false;             // weapon range mode (server started with --range)
    this.lockFrac = 0.05;           // IR lock circle, as a fraction of the view width
    this.lockInfo = null;           // the tracked hull, projected for the HUD
    this.sightRange = null;         // the centre cross's own range reading
    this.wreckPuffs = new Map();    // per-hulk smoke timer
    this.seekerLog = [];            // every IR lock smoke or terrain broke, oldest first
    this.shopOpen = false;          // rearm panel (B) is up: the mouse is a cursor
    this.settingsOpen = false;      // options panel (gear): volume + debug knobs
    this.debug = false;             // server started with MECH_DEBUG=1
    this.shopDraft = emptyDraft();  // edits waiting for CONFIRM
    this.shopDrop = -1;             // which arm's weapon list is pulled down
    this.aimAssist = savedAssist(); // the cross snaps to a pre-aim ring, on by default
    this.assistRing = savedRing();  // x the plain circle, how wide that ring is
    this.aimSnap = null;            // the pre-aim ring the assist caught, if any
    this.denyTimer = 0;             // the empty-trigger message's own clock
    this.last = 0;                  // the frame loop's clock
    this.nameEl = null;
    this.factionChoice = -1;

    // the client's systems: one instance each, all of them reading the app
    this.rwr = new Rwr();
    this.aim = new Aim(this);
    this.lead = new Lead(this);
    /** where the tracked hulls (four channels + the candidate) are believed to be */
    this.beliefs = new Beliefs();
  }

  async boot() {
    return boot(this);
  }

  start() {
    return start(this);
  }

  frame() {
    return frame(this);
  }

  camera(own, dt) {
    return this._camera(own, dt);
  }

  // The camera is a method, not a stage-only call: `g.__cam` in the console
  // replaces `game._camera` to put the eye anywhere (the documented way to look
  // at the terrain), and that hook has to keep working.
  _camera(own, dt) {
    return camera(this, own, dt);
  }

  // The console's free camera: the eye stands anywhere in the world, or rides a
  // hull while it drives - the way to look *at* a machine rather than out of
  // one, which is what the models are checked with.
  //
  //   g.freeCam()                                // the spec now set, or null
  //   g.freeCam(null)                            // back to the cockpit
  //   g.freeCam({ x, y, z, yaw, pitch, zoom })   // a fixed eye
  //   g.freeCam({ id, dist, yaw, height, zoom }) // watch entity `id`
  //   g.freeCam(id)                              // watch it from the standard vantage
  //
  // A parked eye is solved every frame off the entity's drawn pose
  // (`systems/camera.js::freeCamera`), so `yaw` there is the direction from the
  // hull to the eye: the eye keeps that side of the machine as it drives, and
  // looks at its centre however it turns.
  freeCam(spec) {
    if (spec === undefined) return this.freecam;
    if (spec === null || spec === false) {
      this.freecam = null;
      return null;
    }
    this.freecam = typeof spec === 'number' ? { id: spec } : { ...spec };
    return this.freecam;
  }

  // The console's model gallery: a round or a hull placed in the air where and
  // facing where the caller says, drawn every frame by the same emitters the
  // snapshot goes through - the way to read a model (and to compare two of them)
  // without waiting for one to fly past the eye.
  //
  //   g.show({ round: 'loiter' })                            // a loitering munition
  //   g.show({ round: 'saclos', yaw: 0, x, y, z })           // any round, by weapon key
  //   g.show({ hull: 'mech', weapon: ['ac30', 'loiter'] })   // a hull, by unit key
  //   g.show()                                               // what is on show
  //   g.show(null)                                           // take it all away
  //
  // `x` / `y` / `z` are world metres and `yaw` / `pitch` radians; a piece asked
  // for without a position lands in a row in front of the pilot's own hull, one
  // slot further right per piece already on show (`scene/showcase.js`).
  show(spec) {
    return showcase(this, spec);
  }

  // The pilot's own hull, straight off the snapshot (the id is the meta's).
  ownEntity() {
    const m = this.net.meta;
    if (!m || m.mech < 0) return null;
    return this.net.entities.get(m.mech) || null;
  }

  // ------------------------------------------------------------ the notice stack
  message(text, color) {
    this.messages.push({ text, color, life: MSG_LIFE_S });
    if (this.messages.length > 40) this.messages.shift();
  }

  // A payout, said where the money is: a hull is worth its bounty and the number
  // that grew is the one in the corner, so the line goes beside it and fades
  // there.  Nothing about a kill is a `message`: the kill feed is the words and
  // this is the till.
  moneyGain(amount) {
    if (!(amount > 0)) return;
    this.moneyPops.push({ amount, life: MONEY_POP_S });
    if (this.moneyPops.length > 6) this.moneyPops.shift();
  }

  // A kill line, the way every shooter writes one: `killer killed victim with
  // weapon from range away`, the two hulls in their own side's colour, the weapon
  // and the number bold.  The server composes the words and measures the shot (it
  // is the only side that knows who a nameless hull was, and the only one that
  // still had the round when it landed), the client only paints them; the money is
  // `moneyGain`'s.
  killfeed(ev) {
    const segs = [
      { text: ev.killer, fac: ev.kfac, bold: true },
      { text: ' killed ', color: '#93a89c' },
      { text: ev.victim, fac: ev.vfac, bold: true },
    ];
    if (ev.w) segs.push({ text: ' with ', color: '#93a89c' },
                        { text: ev.w.toLowerCase(), color: '#e8f4ee', bold: true });
    // -1 when the server had no muzzle to measure from (a debug knob's own damage,
    // a burst nobody fired): the line keeps its three clauses and drops this one
    if (ev.dist >= 0) segs.push({ text: ' from ', color: '#93a89c' },
                                { text: kmText(ev.dist), color: '#e8f4ee', bold: true },
                                { text: ' away', color: '#93a89c' });
    this.messages.push({ segs, life: KILL_LIFE_S });
    if (this.messages.length > 40) this.messages.shift();
  }

  // ------------------------------------------------------------- aiming doors
  // The geometry lives in `app/systems/aim.js`; these are the names the rest of
  // the client built on, kept because a solve reads better as a verb about the
  // machine than as a call through a system object.
  sightEye(own, at = null) {
    return this.aim.sightEye(own, at);
  }

  sightAim() {
    return this.aim.sightAim();
  }

  muzzle(own, arm, at = null) {
    return this.aim.muzzle(own, arm, at);
  }

  firePose(own) {
    return this.aim.firePose(own);
  }

  ringSolve(own, a) {
    return this.aim.ringSolve(own, a);
  }

  ringPx() {
    return this.aim.ringPx();
  }

  // ------------------------------------------------------------- panel doors
  shopCfg() {
    return shopCfg(this);
  }

  toggleShop() {
    return toggleShop(this);
  }

  closeShop() {
    return closeShop(this);
  }

  confirmShop() {
    return confirmShop(this);
  }

  buy(draft) {
    return buy(this, draft);
  }

  shopClick(x, y) {
    return shopClick(this, x, y);
  }

  toggleSettings() {
    return toggleSettings(this);
  }

  closeSettings() {
    return closeSettings(this);
  }

  toggleAssist() {
    return toggleAssist(this);
  }

  settingsClick(x, y) {
    return settingsClick(this, x, y);
  }

  hudClick(x, y) {
    return hudClick(this, x, y);
  }

  uiClick(x, y) {
    return onUiClick(this, x, y);
  }

  // the HUD's state, for a console session that wants to see what it is drawing
  hudState(own = this.ownEntity()) {
    return hudstate(this, own);
  }
}
