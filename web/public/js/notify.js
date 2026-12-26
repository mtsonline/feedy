// Notifications on this device (Web Push). The browser asks for permission
// only after a tap; the server sends through the browser's push service.
import { get, post } from './api.js';

const key = (s) => Uint8Array.from(atob(s.replace(/-/g, '+').replace(/_/g, '/').padEnd(Math.ceil(s.length / 4) * 4, '=')), c => c.charCodeAt(0));

export const supported = () => 'serviceWorker' in navigator && 'PushManager' in window && 'Notification' in window;

// iPhone and iPad: notifications only for the app on the home screen
export const needsInstall = () => !supported() && (/iPhone|iPad|iPod/.test(navigator.userAgent) ||
  (navigator.platform === 'MacIntel' && navigator.maxTouchPoints > 1));

export const blocked = () => supported() && Notification.permission === 'denied';

async function subscription() {
  // the service worker may be missing (e.g. blocked); do not wait forever
  const reg = await Promise.race([navigator.serviceWorker.ready, new Promise((_, no) => setTimeout(() => no(new Error('no service worker')), 5000))]);
  return { reg, sub: await reg.pushManager.getSubscription() };
}

/** The server's view of this device: { this, devices }, or null when it is off here. */
export async function status() {
  if (!supported() || Notification.permission !== 'granted') return null;
  const { sub } = await subscription();
  if (!sub) return null;
  return post('/push/status', { endpoint: sub.endpoint });
}

const FLAG = 'feedy-push';

async function register(reg, old) {
  let sub = old;
  if (!sub) {
    const { key: k } = await get('/push/key');
    sub = await reg.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: key(k) });
  }
  await post('/push/subscribe', sub.toJSON());
}

/** Asks for permission (needs a tap) and registers this device. */
export async function enable() {
  if (await Notification.requestPermission() !== 'granted') throw new Error('denied');
  const { reg, sub } = await subscription();
  await register(reg, sub);
  localStorage.setItem(FLAG, '1');
}

/** Renews the notifications of this device by itself: some systems (iPhone) drop the
 *  subscription, e.g. after an update of the app. Only where it was switched on, without a question. */
let healedAt = 0;
export async function heal() {
  if (!supported() || Notification.permission !== 'granted' || !localStorage.getItem(FLAG) || Date.now() - healedAt < 10 * 60 * 1000) return;
  healedAt = Date.now();
  const { reg, sub } = await subscription();
  await register(reg, sub);
}

/** Switches this device off. */
export async function disable() {
  localStorage.removeItem(FLAG);
  const { sub } = await subscription();
  if (!sub) return;
  await post('/push/unsubscribe', { endpoint: sub.endpoint });
  await sub.unsubscribe();
}
