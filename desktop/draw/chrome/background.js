'use strict';

const alarmName = 'camp168:receiver';
const major = Number(/(?:Chrome|Chromium)\/(\d+)/.exec(navigator.userAgent)?.[1]);
const periodInMinutes = major >= 120 ? 0.5 : 1;

// Signal presence only. Never query tabs or send page or profile information.
async function announce() {
  try {
    await fetch('http://127.0.0.1:18789/status', {
      method:'POST', credentials:'omit', cache:'no-store', redirect:'error', referrerPolicy:'no-referrer',
      headers:{'Content-Type':'application/json','X-Camp168':'check'},
      body:'{}', signal:AbortSignal.timeout(4000)
    });
  } catch { /* The app may be closed or on a different tab. */ }
}

function activate() {
  chrome.alarms.create(alarmName,{periodInMinutes});
  void announce();
}

chrome.runtime.onInstalled.addListener(activate);
chrome.runtime.onStartup.addListener(activate);
chrome.alarms.onAlarm.addListener(alarm => {
  if (alarm.name === alarmName) void announce();
});
chrome.runtime.onMessage.addListener((message,sender,reply) => {
  if (message?.type !== 'camp168:popup' || sender.id !== chrome.runtime.id ||
      sender.url !== chrome.runtime.getURL('popup.html')) return;
  void announce();
  reply({ok:true});
});

// A browser may discard alarms across restarts or when re-enabling the extension.
chrome.alarms.get(alarmName, alarm => {
  if (!alarm || alarm.periodInMinutes !== periodInMinutes) activate();
});
