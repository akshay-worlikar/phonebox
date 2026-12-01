import { API, PANEL_HEADERS, h, haptic, online, tp } from '../main.js';
import { W } from '../registry.js';

// ---------------------------------------------------------------- Hermes Agent: one-tap prompts
// Opt-in: the agent on the computer talks to the user's own Hermes API server (Settings › General › Hermes) and
// answers only what a tap asks for. Nothing happens until a tap: no timer, no polling, no request on show. A question
// is one start request plus result requests that the agent holds for up to 12 s, so the phone is not woken every
// few seconds. Leaving the page, hiding the app or removing the widget stops the question. The answer is shown
// with textContent (h), so markup in it stays literal, and it is not stored on the phone.

const HOLD_MS = 18_000;      // the bridge gives up on a request after 20 s; the agent holds one for 12 s
const GIVE_UP_MS = 6 * 60_000; // above the agent's own longest deadline (5 min)

/** "Label=Prompt" per line, like the agent reads them; the agent finds the prompt by its position in this list. */
export function hermesPrompts(lines) {
  const out = [];
  for (const line of Array.isArray(lines) ? lines : []) {
    const text = typeof line === 'string' ? line.trim() : '';
    if (!text) continue;
    const eq = text.indexOf('=');
    const prompt = eq > 0 ? text.slice(eq + 1).trim() : text;
    if (!prompt) continue;
    const label = (eq > 0 ? text.slice(0, eq).trim() : '') || (prompt.length <= 24 ? prompt : prompt.slice(0, 24).trimEnd() + '…');
    out.push({ label });
    if (out.length >= 12) break;
  }
  return out;
}

async function call(path, method, signal) {
  const ctl = new AbortController();
  const stop = () => ctl.abort();
  signal.addEventListener('abort', stop);
  const timer = setTimeout(stop, HOLD_MS);
  try {
    const r = await fetch(API + path, { method, signal: ctl.signal, cache: 'no-store', headers: { ...PANEL_HEADERS, 'X-PhoneBox-Timeout': String(HOLD_MS) } });
    if (!r.ok) throw new Error('HTTP ' + r.status);
    return await r.json();
  } finally { clearTimeout(timer); signal.removeEventListener('abort', stop); }
}

W.hermes = {
  needs: [],
  create(box, { o, w }) {
    const prompts = hermesPrompts(o.prompts);
    const out = h('div', 'hm-out', '');
    const buttons = prompts.map((p, i) => {
      const b = h('button', 'hm-btn', p.label);
      b.type = 'button';
      b.addEventListener('click', () => ask(i));
      return b;
    });
    const stopBtn = h('button', 'hm-btn hm-stop', '✕');
    stopBtn.type = 'button';
    stopBtn.hidden = true;
    const row = h('div', 'hm-row', buttons, stopBtn);
    box.append(...(o.title ? [h('div', 'w-title', o.title)] : []), row, out);

    let ctl = null, job = null;
    const setBusy = (busy) => {
      for (const b of buttons) b.disabled = busy;
      stopBtn.hidden = !busy;
      box.classList.toggle('hm-busy', busy);
    };
    const show = (text, bad) => { out.textContent = text; box.classList.toggle('bad', !!bad); out.scrollTop = 0; };

    // stops the question here and tells the agent to stop waiting on Hermes (best effort: the agent has its own deadline too)
    const tell = (id) => {
      const quick = new AbortController();
      setTimeout(() => quick.abort(), 3000);
      call('/hermes/cancel/' + encodeURIComponent(id), 'POST', quick.signal).catch(() => {});
    };
    const cancel = () => {
      const running = ctl, id = job;
      ctl = null; job = null;
      if (running) running.abort();
      if (id) tell(id);
      setBusy(false);
    };

    async function ask(i) {
      if (ctl) return;
      if (!online) { show(tp('The computer is not connected'), true); return; }
      haptic();
      const mine = ctl = new AbortController();
      setBusy(true);
      show('…');
      const began = Date.now();
      try {
        const start = await call(`/hermes/ask/${encodeURIComponent(w.id)}/${i}`, 'POST', mine.signal);
        if (!start.ok) { show(start.error || tp('Hermes did not answer'), true); return; }
        job = start.job;
        // each request returns the moment Hermes answers or after the agent's hold; there is no timer between them
        for (;;) {
          const r = await call('/hermes/result/' + encodeURIComponent(job), 'GET', mine.signal);
          if (r.done) { show(r.ok ? r.text : (r.error || tp('Hermes did not answer')), !r.ok); job = null; return; }
          if (Date.now() - began > GIVE_UP_MS) { show(tp('Hermes did not answer'), true); return; }
        }
      } catch (e) {
        if (ctl === mine) show(tp('Lost the connection to the computer'), true); // not retried: asking twice is the user's call
      } finally {
        if (ctl === mine) { const id = job; ctl = null; job = null; if (id) tell(id); setBusy(false); }
      }
    }

    stopBtn.addEventListener('click', () => { cancel(); show(tp('Cancelled')); });
    // a hidden app must not keep waiting
    const onHide = () => { if (document.hidden && ctl) { cancel(); show(tp('Stopped: you left the page'), true); } };
    document.addEventListener('visibilitychange', onHide);
    // so does swiping to another page (every page stays mounted, side by side)
    const seen = typeof IntersectionObserver === 'function' ? new IntersectionObserver((es) => {
      if (ctl && es.length && !es[es.length - 1].isIntersecting) { cancel(); show(tp('Stopped: you left the page'), true); }
    }) : null;
    seen?.observe(box);
    return {
      update() {},
      destroy() { document.removeEventListener('visibilitychange', onHide); seen?.disconnect(); cancel(); },
    };
  },
};
