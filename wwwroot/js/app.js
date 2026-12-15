const DEMO_USER = {
  name: '',
  employeeId: '',
  sntopid: '',
  department: '',
  departmentId: '',
  dpcnm: '',
  title: '',
  dutnm: '',
};
function getUser() {
  try {
    return { ...DEMO_USER, ...JSON.parse(sessionStorage.getItem('meetingLoginUser') || '{}') };
  } catch {
    return DEMO_USER;
  }
}

const LOGIN_PAGES = new Set([
  'dashboard.html',
  'sign-in.html',
  'my-meetings.html',
  'create-meeting.html',
  'meeting-detail.html',
  'qr.html',
  'attendance.html',
]);
function currentPageName() {
  return (location.pathname.split('/').pop() || '').toLowerCase();
}
function requireLogin() {
  if (!LOGIN_PAGES.has(currentPageName())) return true;
  if (sessionStorage.getItem('meetingLoginUser')) return true;
  location.replace('./');
  return false;
}
// 清除瀏覽器裡的登入資料。真正的登入狀態在伺服器簽發的 HttpOnly cookie，登出時要一併請伺服器清除。
function clearDesktopSession() {
  [
    'meetingLoginUser',
    'meetingFlash',
    'meetingLiffMeeting',
    'meetingLiffUser',
  ].forEach((k) => sessionStorage.removeItem(k));
  try {
    localStorage.removeItem('meetingLoginUser');
    localStorage.removeItem('meetingLiffUser');
  } catch {}
}
async function logoutDesktop() {
  try {
    await fetch('api/auth/logout', { method: 'POST' });
  } catch {}
  clearDesktopSession();
  location.replace('./');
}
requireLogin();
// 登出後按上一頁，瀏覽器可能直接顯示快取的頁面，要再檢查一次
window.addEventListener('pageshow', () => requireLogin());

function qs(s) {
  return document.querySelector(s);
}
function setPageBusy(isBusy, message = '資料載入中…') {
  let overlay = document.getElementById('pageBusyOverlay');
  if (isBusy) {
    if (!overlay) {
      overlay = document.createElement('div');
      overlay.id = 'pageBusyOverlay';
      overlay.className = 'page-busy-overlay';
      overlay.innerHTML = `<div class="page-busy-card"><span class="page-busy-spinner" aria-hidden="true"></span><span class="page-busy-text"></span></div>`;
      document.body.appendChild(overlay);
    }
    const text = overlay.querySelector('.page-busy-text');
    if (text) text.textContent = message;
    requestAnimationFrame(() => overlay.classList.add('show'));
  } else if (overlay) {
    overlay.classList.remove('show');
    setTimeout(() => overlay.remove(), 120);
  }
}

// 部門、人員名單這種不常變的資料，同一頁只抓一次
const apiCache = new Map();
function cachedApi(url) {
  if (!apiCache.has(url)) apiCache.set(url, apiJson(url));
  return apiCache.get(url);
}
function esc(s = '') {
  return String(s).replace(
    /[&<>"']/g,
    (m) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[m],
  );
}
function localDateString(d = new Date()) {
  return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`;
}
function meetingWindow(m) {
  const date = String(m?.date || '');
  const start = new Date(m?.startDateTime || `${date}T${m?.start || '00:00'}:00`);
  const end = new Date(m?.endDateTime || `${date}T${m?.end || '00:00'}:00`);
  // 開放簽到的時間由後端設定（CheckIn:OpenMinutesBeforeStart）
  const openAt = new Date(m?.checkInOpenAt || start);
  return { start, end, openAt };
}
function getAccess(m, now = new Date()) {
  const { end, openAt } = meetingWindow(m);
  if (now < openAt) return 'pending';
  if (now > end) return 'closed';
  return 'open';
}
function formatDateTimeHM(value) {
  const d = new Date(value);
  return Number.isNaN(d.getTime())
    ? ''
    : `${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`;
}
function shell(active = '') {
  const u = getUser();
  const displayName = u.name || '使用者';
  const displayEmployee = (u.sntopid || u.employeeId || '').trim() || '未設定';
  const displayDepartment = (u.dpcnm || u.department || u.departmentId || '').trim() || '未設定';
  const displayTitle = (u.dutnm || u.title || '').trim() || '未設定';
  return `<header class="app-header"><a class="brand" href="dashboard.html" aria-label="回主選單"><img src="assets/logo.svg" alt="示範醫院"></a><div class="header-actions">${currentPageName() === 'dashboard.html' ? '' : '<a class="main-menu-btn" href="dashboard.html">主選單</a>'}<div class="user-wrap"><button class="user-btn" id="userBtn"><span class="avatar">${esc(displayName[0] || '使')}</span><span class="user-text"><strong>${esc(displayName)}</strong><span>${esc(displayDepartment)} · ${esc(displayTitle)}</span></span>⌄</button><div class="user-menu" id="userMenu"><div class="user-card"><strong>${esc(displayName)}</strong><br>員工編號：${esc(displayEmployee)}<br>單位：${esc(displayDepartment)}<br>職稱：${esc(displayTitle)}</div><button class="menu-link" id="logoutBtn">登出</button></div></div></div></header>`;
}
function renderShell() {
  const root = qs('#shell');
  if (!root) return;
  root.innerHTML = shell();
  qs('#userBtn').onclick = () => qs('#userMenu').classList.toggle('open');
  qs('#logoutBtn').onclick = logoutDesktop;
}
function initShell() {
  renderShell();
  // 點選單以外的地方就關閉
  document.addEventListener('click', (e) => {
    if (!e.target.closest('.user-wrap')) qs('#userMenu')?.classList.remove('open');
  });
}
function getDialog() {
  let root = qs('#systemDialog');
  if (root) return root;
  root = document.createElement('div');
  root.id = 'systemDialog';
  root.className = 'system-dialog-backdrop';
  root.innerHTML = `<div class="system-dialog" role="dialog" aria-modal="true" aria-labelledby="systemDialogMessage">
    <div class="system-dialog-icon" id="systemDialogIcon">!</div>
    <div class="system-dialog-message" id="systemDialogMessage"></div>
    <div class="system-dialog-actions">
      <button class="btn btn-light" id="systemDialogCancel" type="button">取消</button>
      <button class="btn btn-primary" id="systemDialogConfirm" type="button">確定</button>
    </div>
  </div>`;
  document.body.appendChild(root);
  return root;
}
function showDialog(message, { type = 'warning', confirmText = '確定' } = {}) {
  return new Promise((resolve) => {
    const root = getDialog(),
      icon = qs('#systemDialogIcon'),
      msg = qs('#systemDialogMessage'),
      cancel = qs('#systemDialogCancel'),
      confirm = qs('#systemDialogConfirm');
    root.className = `system-dialog-backdrop open type-${type}`;
    icon.textContent =
      type === 'success' ? '✓' : type === 'error' ? '×' : type === 'info' ? 'i' : '!';
    msg.textContent = message || '';
    cancel.style.display = 'none';
    confirm.textContent = confirmText;
    const close = () => {
      root.classList.remove('open');
      confirm.onclick = null;
      root.onclick = null;
      resolve(true);
    };
    confirm.onclick = close;
    root.onclick = (e) => {
      if (e.target === root) close();
    };
    setTimeout(() => confirm.focus(), 0);
  });
}
function showConfirm(
  message,
  { type = 'warning', confirmText = '確定', cancelText = '取消' } = {},
) {
  return new Promise((resolve) => {
    const root = getDialog(),
      icon = qs('#systemDialogIcon'),
      msg = qs('#systemDialogMessage'),
      cancel = qs('#systemDialogCancel'),
      confirm = qs('#systemDialogConfirm');
    root.className = `system-dialog-backdrop open type-${type}`;
    icon.textContent =
      type === 'success' ? '✓' : type === 'error' ? '×' : type === 'info' ? 'i' : '!';
    msg.textContent = message || '';
    cancel.style.display = 'inline-flex';
    cancel.textContent = cancelText;
    confirm.textContent = confirmText;
    const close = (value) => {
      root.classList.remove('open');
      confirm.onclick = null;
      cancel.onclick = null;
      root.onclick = null;
      resolve(value);
    };
    confirm.onclick = () => close(true);
    cancel.onclick = () => close(false);
    root.onclick = (e) => {
      if (e.target === root) close(false);
    };
    setTimeout(() => confirm.focus(), 0);
  });
}
function notifySuccess(message) {
  return showDialog(message, { type: 'success' });
}
function notifyWarning(message) {
  return showDialog(message, { type: 'warning' });
}
function notifyError(message) {
  return showDialog(message, { type: 'error' });
}
function notifyInfo(message) {
  return showDialog(message, { type: 'info' });
}
function toast(msg, type = 'warning') {
  return showDialog(msg, { type });
}
function meetingCard(m, mode = 'sign') {
  const isMine = mode === 'mine';
  const canViewQr = m.relation === 'host';
  const href = isMine
    ? `meeting-detail.html?id=${encodeURIComponent(m.id)}`
    : canViewQr
      ? `qr.html?id=${encodeURIComponent(m.id)}`
      : `meeting-detail.html?id=${encodeURIComponent(m.id)}&from=today`;
  const buttonText = isMine ? '查看會議' : canViewQr ? '查看 QR Code' : '查看會議資訊';
  const relationText = m.relation === 'host' ? '我發起的' : '我受邀的';
  const state = getAccess(m);
  const stateTag = isMine
    ? `<span class="tag ${state}">${{ open: '進行中', pending: '尚未開始', closed: '已結束' }[state]}</span>`
    : '';
  const hosts = Array.isArray(m.hosts) && m.hosts.length ? m.hosts.join('、') : m.host || '無';
  const deleteButton =
    isMine && m.canDelete
      ? `<button class="btn btn-outline meeting-quick-delete" type="button" data-delete-meeting="${esc(m.id)}" data-delete-name="${esc(m.name)}" aria-label="刪除 ${esc(m.name)}" title="刪除會議">🗑</button>`
      : '';
  return `<article class="meeting-card"><div><h3>${esc(m.name)}</h3><div class="meeting-meta"><span>📅 ${m.date} ${m.start}-${m.end}</span><span>📍 ${esc(m.location || '無')}</span><span>主持人：${esc(hosts)}</span></div><div class="tags">${stateTag}${m.relation === 'host' ? '' : `<span class="tag ${m.relation}">${relationText}</span>`}</div></div><div class="meeting-card-actions"><a class="btn btn-primary" href="${href}">${buttonText}</a>${deleteButton}</div></article>`;
}

// 出席統計規則：
//   固定名單會議：應到人數 = 參與名單人數，出席率 = 名單內實到 ÷ 名單人數。
//   開放非名單人員加入：沒有應到人數與出席率，只統計實到人數。
function attendanceSummary(m, rows) {
  // 有簽到時間才算出席；資料庫不允許沒有簽到時間的出席紀錄。
  const present = (r) => !!r.in;
  if (m?.allowWalkIn) return { open: true, attended: rows.filter(present).length };
  // 出席率的分母只算受邀者；現場加入的院內人員與訪客都不計入。
  const listed = rows.filter((r) =>
    r.source ? r.source === 'Invited' : r.participantType !== 'External',
  );
  const attended = listed.filter(present).length,
    expected = listed.length;
  return {
    open: false,
    attended,
    expected,
    rate: expected ? Math.round((attended / expected) * 100) : 0,
  };
}
async function apiJson(url, options = {}) {
  const headers = new Headers(options.headers || {});
  if (options.body && !headers.has('Content-Type')) headers.set('Content-Type', 'application/json');
  const response = await fetch(url, { ...options, headers });
  // 登入逾時就回登入頁
  if (response.status === 401 && LOGIN_PAGES.has(currentPageName())) {
    clearDesktopSession();
    location.replace('./');
    throw new Error('登入已逾時，請重新登入。');
  }
  const data = await response.json().catch(() => null);
  if (!response.ok || !data) throw new Error(data?.message || `系統錯誤（${response.status}）`);
  return data;
}
function currentUserID() {
  const u = getUser();
  return u.userID || u.operatorId || u.employeeNo || u.employeeId || u.sntopid || '';
}
function toMeeting(value) {
  return value?.meeting || value;
}

// 90 分鐘閒置自動登出（所有登入後頁面共用）
(function setupIdleLogout() {
  if (!LOGIN_PAGES.has(currentPageName()) || !sessionStorage.getItem('meetingLoginUser')) return;
  const IDLE_MS = 90 * 60 * 1000;
  const WARNING_MS = 60 * 1000;
  let logoutTimer, warningTimer;
  function goLogin() {
    logoutDesktop();
  }
  function showIdleWarning() {
    if (document.querySelector('#idleWarningOverlay')) return;
    const overlay = document.createElement('div');
    overlay.id = 'idleWarningOverlay';
    overlay.className = 'confirm-overlay';
    overlay.innerHTML =
      '<section class="confirm-dialog center-message" role="alertdialog" aria-modal="true"><div class="dialog-icon">!</div><h2>即將自動登出</h2><p>系統已閒置 89 分鐘，若 1 分鐘內沒有操作將自動登出。</p><div class="actions"><button class="btn btn-primary" type="button">繼續使用</button></div></section>';
    document.body.appendChild(overlay);
    overlay.querySelector('button').onclick = () => {
      overlay.remove();
      resetIdleTimer();
    };
  }
  function resetIdleTimer() {
    clearTimeout(logoutTimer);
    clearTimeout(warningTimer);
    document.querySelector('#idleWarningOverlay')?.remove();
    warningTimer = setTimeout(showIdleWarning, IDLE_MS - WARNING_MS);
    logoutTimer = setTimeout(goLogin, IDLE_MS);
  }
  ['click', 'keydown', 'input', 'change', 'touchstart', 'pointerdown'].forEach((eventName) =>
    document.addEventListener(eventName, resetIdleTimer, { passive: true }),
  );
  resetIdleTimer();
})();
