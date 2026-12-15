// The shell's own two pages: "which server?" (no address configured) and "the server cannot be reached" (the
// shell retries with back-off and loads the application as soon as the node answers; in its `crashed` form, after the
// page's process kept failing, it says the application cannot be shown and only the person's retry loads it). They talk to the shell only
// through the four `local_*` commands, which no other origin is given.
'use strict';

const TEXT = {
  tr: {
    setupTitle: 'Yankı sunucusu',
    setupBody: 'Kurumunuzun Yankı sunucusunun adresini yazın. Bilmiyorsanız BT ekibinize sorun.',
    addressLabel: 'Sunucu adresi',
    connect: 'Bağlan',
    'error.empty': 'Bir adres yazın.',
    'error.invalid': 'Bu bir sunucu adresi değil.',
    'error.not-https': 'Adres https ile başlamalı.',
    'error.credentials': 'Adreste kullanıcı adı ya da parola olmamalı.',
    'error.too-long': 'Adres çok uzun.',
    unreachableTitle: 'Sunucuya ulaşılamıyor',
    unreachableBody:
      'Yankı sunucusu yanıt vermiyor. Ağ bağlantınızı denetleyin; Yankı yeniden deneyecek.',
    invalidPolicyTitle: 'Sunucu adresi geçersiz',
    invalidPolicyBody:
      'Yöneticinizin ayarladığı sunucu adresi kullanılamıyor (https olmalı). BT ekibinize bildirin.',
    retryNow: 'Şimdi dene',
    changeAddress: 'Adresi değiştir',
    retryIn: '{n} saniye sonra yeniden denenecek.',
    retrying: 'Deneniyor…',
    crashedTitle: 'Uygulama gösterilemiyor',
    crashedBody:
      'Yankı birkaç kez yeniden yüklendi ama sayfa açık kalmadı. Yeniden denemek için düğmeye basın; sorun sürerse BT ekibinize bildirin.',
  },
  en: {
    setupTitle: 'Yankı server',
    setupBody:
      "Enter the address of your organization's Yankı server. If you do not know it, ask your IT team.",
    addressLabel: 'Server address',
    connect: 'Connect',
    'error.empty': 'Enter an address.',
    'error.invalid': 'This is not a server address.',
    'error.not-https': 'The address must start with https.',
    'error.credentials': 'The address must not contain a user name or password.',
    'error.too-long': 'The address is too long.',
    unreachableTitle: 'The server cannot be reached',
    unreachableBody:
      'The Yankı server does not answer. Check your network connection; Yankı will try again.',
    invalidPolicyTitle: 'The server address is not valid',
    invalidPolicyBody:
      'The server address set by your administrator cannot be used (it must be https). Tell your IT team.',
    retryNow: 'Try now',
    changeAddress: 'Change address',
    retryIn: 'Trying again in {n} seconds.',
    retrying: 'Trying…',
    crashedTitle: 'The application cannot be shown',
    crashedBody:
      'Yankı was loaded again several times but the page did not stay open. Press the button to try again; if it keeps happening, tell your IT team.',
  },
};

const invoke = (cmd, args) => window.__TAURI_INTERNALS__.invoke(cmd, args);
let t = TEXT.tr;

function apply(root = document) {
  for (const el of root.querySelectorAll('[data-text]')) el.textContent = t[el.dataset.text] ?? '';
}

async function setup(state) {
  const form = document.getElementById('form');
  const input = document.getElementById('address');
  const error = document.getElementById('error');
  // Reached from "change address": the current address is there to correct.
  if (typeof state.address === 'string') input.value = state.address;
  input.focus();
  form.addEventListener('submit', async (event) => {
    event.preventDefault();
    error.hidden = true;
    try {
      const result = await invoke('local_set_address', { address: input.value });
      if (!result.ok) {
        error.textContent = t[`error.${result.error}`] ?? t['error.invalid'];
        error.hidden = false;
      }
    } catch {
      error.textContent = t['error.invalid'];
      error.hidden = false;
    }
  });
}

async function unreachable(state) {
  const status = document.getElementById('status');
  const change = document.getElementById('change');
  const retry = document.getElementById('retry');
  if (state.invalidPolicy) {
    document.getElementById('title').textContent = t.invalidPolicyTitle;
    document.getElementById('body').textContent = t.invalidPolicyBody;
    retry.hidden = true;
    return;
  }
  const ignore = () => undefined;
  if (state.crashed) {
    // The page's process kept failing: the shell loads nothing by itself until the person retries.
    document.getElementById('title').textContent = t.crashedTitle;
    document.getElementById('body').textContent = t.crashedBody;
    retry.addEventListener('click', () => {
      status.textContent = t.retrying;
      invoke('local_retry_now', {}).catch(ignore);
    });
    return;
  }
  document.getElementById('address').textContent = state.address ?? '';
  change.hidden = !state.canChange;
  retry.addEventListener('click', () => {
    status.textContent = t.retrying;
    invoke('local_retry_now', {}).catch(ignore);
  });
  change.addEventListener('click', () => {
    invoke('local_change_address', {}).catch(ignore);
  });
  const tick = async () => {
    try {
      const s = await invoke('local_state', {});
      status.textContent =
        s.nextRetrySeconds === null || s.nextRetrySeconds === undefined
          ? t.retrying
          : s.nextRetrySeconds > 0
            ? t.retryIn.replace('{n}', String(s.nextRetrySeconds))
            : t.retrying;
    } catch {
      // The page is being replaced.
    }
  };
  await tick();
  setInterval(tick, 1000);
}

async function main() {
  let state = { language: navigator.language.startsWith('tr') ? 'tr' : 'en' };
  try {
    state = await invoke('local_state', {});
  } catch {
    // Not inside the shell: the texts still show.
  }
  t = TEXT[state.language] ?? TEXT.en;
  document.documentElement.lang = state.language === 'tr' ? 'tr' : 'en';
  apply();
  if (document.body.dataset.page === 'setup') await setup(state);
  else await unreachable(state);
}

void main();
