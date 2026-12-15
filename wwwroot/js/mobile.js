const params = new URLSearchParams(location.search);
const source = params.get('source') || '';
const qrToken = (params.get('token') || '').trim();
// 開發模式：mobile.html?source=dev&token=...&testEmpNo=10001（或 testGuest=1）
const testEmpNo = (params.get('testEmpNo') || '').trim();
const isTestGuest = params.get('testGuest') === '1';

let mobileSession = sessionStorage.getItem('meetingMobileSession') || '';
let user = {};
let meeting = null;
let attendance = {};
let participants = [];
let selectedProxyEmpNo = '';
let isSaving = false;
let isLoading = false;

function saveSession(result) {
  mobileSession = result.mobileSession;
  user = { ...result.user, requiresProfile: result.requiresProfile };
  meeting = result.meeting;
  sessionStorage.setItem('meetingMobileSession', mobileSession);
  sessionStorage.setItem('meetingLoginUser', JSON.stringify(user));
  sessionStorage.setItem('meetingLiffMeeting', JSON.stringify(meeting));
}

// 由 liff-entry.html 驗證後才會有這些資料，而且要是同一張 QR Code
function readSession() {
  try {
    user = JSON.parse(sessionStorage.getItem('meetingLoginUser') || 'null');
    meeting = JSON.parse(sessionStorage.getItem('meetingLiffMeeting') || 'null');
  } catch {
    return false;
  }
  return !!(mobileSession && user && meeting && qrToken && meeting.qrToken === qrToken);
}

async function devLogin() {
  if (!qrToken || (!testEmpNo && !isTestGuest)) {
    renderError('開發模式需要 token，並指定 testEmpNo 或 testGuest=1。');
    return false;
  }
  try {
    const result = await apiJson(
      isTestGuest ? 'api/dev/mobile-guest-session' : 'api/dev/mobile-session',
      {
        method: 'POST',
        body: JSON.stringify(isTestGuest ? { qrToken } : { empNo: testEmpNo, qrToken }),
      },
    );
    saveSession(result);
    return true;
  } catch (e) {
    renderError(e.message);
    return false;
  }
}

function mobileApi(url, options = {}) {
  return apiJson(url, {
    ...options,
    headers: { ...(options.headers || {}), 'X-Meeting-Session': mobileSession },
  });
}

const isStaff = (row) => row.source !== 'guest';
const formatPerson = (row) => `${row.name}（${row.empNo}）`;

function renderMeetingHero(m) {
  return `
        <section class="mobile-meeting-hero">
          <h1>${esc(m.name)}</h1>
          ${m.subtitle ? `<p class="mobile-meeting-subtitle">${esc(m.subtitle)}</p>` : ''}
          <div class="mobile-meeting-facts">
            <div><span>日期</span><strong>${esc(m.date)}</strong></div>
            <div><span>時間</span><strong>${esc(m.start)}－${esc(m.end)}</strong></div>
            <div class="wide"><span>地點</span><strong>${esc(m.location || '無')}</strong></div>
          </div>
        </section>`;
}

function renderGuestProfile() {
  mobileTopUser.innerHTML = `<strong class="mobile-top-user-name">訪客</strong>`;
  mobileContent.innerHTML = `${renderMeetingHero(meeting)}
        <section class="mobile-operation-card">
          <h2 class="mobile-section-heading">填寫簽到資料</h2>
          <p class="mobile-section-description">請直接填寫以下資料。</p>
          <p class="mobile-help">院內員工請先洽資訊室完成 LINE 綁定。</p>
          <div class="field guest-profile-field"><label for="guestOrganization">單位</label><input id="guestOrganization" type="text" maxlength="200" autocomplete="organization" placeholder="請輸入單位"></div>
          <div class="field guest-profile-field"><label for="guestName">姓名</label><input id="guestName" type="text" maxlength="100" autocomplete="name" placeholder="請輸入姓名"></div>
          <div class="field guest-profile-field"><label for="guestTitle">職稱</label><input id="guestTitle" type="text" maxlength="100" placeholder="請輸入職稱"></div>
          <div class="guest-profile-actions"><button id="guestProfileConfirm" class="mobile-action-btn checkin" type="button">確定並進入簽到</button></div>
          <p id="guestProfileState" class="mobile-help">未完整輸入資料前無法使用簽到功能。</p>
        </section>`;

  guestProfileConfirm.addEventListener('click', saveGuestProfile);
}

async function saveGuestProfile() {
  if (isSaving) return;
  const organization = guestOrganization.value.trim();
  const name = guestName.value.trim();
  const title = guestTitle.value.trim();
  if (!organization || !name || !title) {
    await showDialog('請完整輸入單位、姓名及職稱。');
    return;
  }
  if (!(await confirmGuestProfile({ organization, name, title }))) return;
  isSaving = true;
  try {
    const result = await mobileApi(
      `api/meetings/${encodeURIComponent(meeting.meetingNo)}/guest-profile`,
      { method: 'POST', body: JSON.stringify({ organization, name, title }) },
    );
    saveSession({ ...result, requiresProfile: false, meeting });
    await loadPage();
  } catch (e) {
    await showDialog(e.message, { type: 'error' });
  } finally {
    isSaving = false;
  }
}

async function loadPage() {
  if (user.requiresProfile) return renderGuestProfile();
  if (isLoading) return;
  isLoading = true;
  try {
    const meetingNo = encodeURIComponent(meeting.meetingNo);
    const [result, myAttendance] = await Promise.all([
      mobileApi(`api/meetings/by-token/${encodeURIComponent(qrToken)}`),
      mobileApi(`api/meetings/${meetingNo}/my-attendance`),
    ]);
    meeting = result.meeting;
    participants = result.participants;
    attendance = myAttendance;
    render();
  } catch (e) {
    renderError(e.message);
  } finally {
    isLoading = false;
  }
}

function renderError(message) {
  mobileContent.innerHTML = `<section class="mobile-error"><h1>無法開啟會議</h1><p>${esc(message)}</p></section>`;
}

function render() {
  const state = getAccess(meeting);
  const isSignedIn = !!attendance.in;
  const isSignedOut = !!attendance.out;
  const proxyEmpNo = attendance.proxyEmpNo;
  const hasProxy = !!proxyEmpNo;
  const proxyName = attendance.proxyName || proxyEmpNo;

  mobileTopUser.innerHTML = `
          <span class="mobile-top-user-dept">${esc(user.department || '未取得')}</span>
          <strong class="mobile-top-user-name">${esc(user.name || '未取得')}${user.isGuest ? '' : ` · ${esc(user.empNo)}`}</strong>
          <small class="mobile-top-user-meta">${esc(user.title || '未取得')}</small>
        `;

  // 已經被別人代簽的人不能再代簽，除非就是自己代簽的（才能幫他簽退）
  const proxyRows = participants.filter(
    (row) => isStaff(row) && row.empNo !== user.empNo && (!row.in || row.proxyEmpNo === user.empNo),
  );

  mobileContent.innerHTML = `${renderMeetingHero(meeting)}

        <section class="mobile-operation-card">
          <h2 class="mobile-section-heading">本人簽到／簽退</h2>
          <div class="mobile-record-summary">
            <div><span>簽到時間</span><strong>${esc(attendance.in || '尚未簽到')}</strong></div>
            <div><span>簽退時間</span><strong>${esc(attendance.out || '尚未簽退')}</strong></div>
          </div>
          <div class="mobile-actions primary-mobile-actions">
            <button id="signInButton" class="mobile-action-btn checkin" type="button" ${hasProxy || isSignedIn || state !== 'open' ? 'disabled' : ''}>${hasProxy ? '已由代理人簽到' : isSignedIn ? '已完成簽到' : '簽到'}</button>
            <button id="signOutButton" class="mobile-action-btn checkout" type="button" ${hasProxy || !isSignedIn || isSignedOut ? 'disabled' : ''}>${hasProxy ? '由代理人簽退' : isSignedOut ? '已完成簽退' : '簽退'}</button>
          </div>
          <p class="mobile-help">${
            hasProxy
              ? isSignedOut
                ? `已由 ${esc(proxyName)}（${esc(proxyEmpNo)}）完成代簽到／簽退。`
                : `已由 ${esc(proxyName)}（${esc(proxyEmpNo)}）代簽，請由原代簽人完成簽退。`
              : state === 'pending'
                ? '目前尚未開放簽到。'
                : state === 'closed'
                  ? '本會議已結束，無法再簽到。'
                  : '本人簽到與簽退會立即寫入簽到名單。'
          }</p>
        </section>

        <section class="mobile-operation-card mobile-delegation-card ${meeting.walkIn ? 'is-disabled' : ''}">
          <h2 class="mobile-section-heading">院內人員代簽</h2>
          <p class="mobile-section-description">${meeting.walkIn ? '此會議允許非名單人員加入，因此不可代簽。' : '所有本次會議的院內參與者皆可替其他院內人員代簽，系統會記錄實際操作人。'}</p>
          <div class="field">
            <label for="proxyPerson">代簽對象</label>
            <select id="proxyPerson" ${meeting.walkIn ? 'disabled' : ''}>
              <option value="">請選擇院內參與者</option>
              ${proxyRows
                .map(
                  (row) => `
                <option value="${esc(row.empNo)}" ${row.empNo === selectedProxyEmpNo ? 'selected' : ''}>
                  ${esc(formatPerson(row))}
                </option>`,
                )
                .join('')}
            </select>
          </div>
          <div id="proxyState" class="mobile-selection-state">${meeting.walkIn ? '此會議不可代簽' : '請先選擇代簽對象。'}</div>
          <div class="mobile-actions">
            <button id="proxySignIn" class="mobile-action-btn checkin" type="button" disabled>代為簽到</button>
            <button id="proxySignOut" class="mobile-action-btn checkout" type="button" disabled>代為簽退</button>
          </div>
        </section>
      `;

  signInButton.addEventListener('click', () => saveOwnAttendance('signin'));
  signOutButton.addEventListener('click', () =>
    confirmAction(
      '確定要簽退嗎？',
      '簽退後無法再次於手機修改簽退時間。如需更正，請由主持人於簽到單調整。',
      () => saveOwnAttendance('signout'),
    ),
  );

  function updateProxyButtons() {
    const row = proxyRows.find((x) => x.empNo === proxyPerson.value);
    if (meeting.walkIn || !row) {
      proxySignIn.disabled = true;
      proxySignOut.disabled = true;
      return;
    }
    selectedProxyEmpNo = row.empNo;
    proxyState.textContent = `${formatPerson(row)}｜簽到：${row.in || '尚未簽到'}｜簽退：${row.out || '尚未簽退'}`;
    proxySignIn.disabled = !!row.in || state !== 'open';
    proxySignOut.disabled = !row.in || !!row.out;
  }

  proxyPerson.addEventListener('change', () => {
    selectedProxyEmpNo = proxyPerson.value;
    if (!selectedProxyEmpNo) proxyState.textContent = '請先選擇代簽對象。';
    updateProxyButtons();
  });
  updateProxyButtons();
  proxySignIn.addEventListener('click', () => saveProxy('signin'));
  proxySignOut.addEventListener('click', () => saveProxy('signout'));
}

async function postAttendance(url, body, successMessage) {
  if (isSaving) return;
  isSaving = true;
  try {
    await mobileApi(url, { method: 'POST', body: JSON.stringify(body) });
    await showDialog(successMessage, { type: 'success' });
  } catch (e) {
    await showDialog(e.message, { type: 'error' });
  } finally {
    isSaving = false;
    await loadPage();
  }
}

function saveOwnAttendance(action) {
  return postAttendance(
    `api/meetings/${encodeURIComponent(meeting.meetingNo)}/attendance/${action}`,
    {},
    action === 'signin'
      ? '簽到成功，電腦端簽到名單將自動更新。'
      : '簽退成功，電腦端簽到名單將自動更新。',
  );
}

function saveProxy(action) {
  const row = participants.find((x) => x.empNo === proxyPerson.value);
  if (!row) return showDialog('請先選擇院內代簽對象。');
  const save = () =>
    postAttendance(
      `api/meetings/${encodeURIComponent(meeting.meetingNo)}/attendance/proxy`,
      { action, empNo: row.empNo },
      action === 'signin' ? '代簽到成功，簽到名單將自動更新。' : '代簽退成功，簽到名單將自動更新。',
    );
  if (action === 'signout')
    return confirmAction(
      '確定要代為簽退嗎？',
      `${formatPerson(row)}。簽退後無法再次於手機修改簽退時間。如需更正，請由主持人於簽到單調整。`,
      save,
    );
  save();
}

function confirmGuestProfile({ organization, name, title }) {
  return new Promise((resolve) => {
    const overlay = document.createElement('div');
    overlay.className = 'mobile-confirm-overlay';
    overlay.innerHTML = `<section class="mobile-confirm-dialog guest-confirm-dialog"><div class="confirm-symbol">!</div><h2>請確認簽到資料</h2><div class="guest-confirm-summary"><div><span>單位</span><strong>${esc(organization)}</strong></div><div><span>姓名</span><strong>${esc(name)}</strong></div><div><span>職稱</span><strong>${esc(title)}</strong></div></div><p>確認後將以此資料進入簽到介面。</p><div class="mobile-confirm-actions"><button class="btn btn-light" data-cancel>取消</button><button class="btn btn-primary" data-confirm>確認</button></div></section>`;
    document.body.appendChild(overlay);
    overlay.querySelector('[data-cancel]').onclick = () => {
      overlay.remove();
      resolve(false);
    };
    overlay.querySelector('[data-confirm]').onclick = () => {
      overlay.remove();
      resolve(true);
    };
  });
}

function confirmAction(title, message, onConfirm) {
  const overlay = document.createElement('div');
  overlay.className = 'mobile-confirm-overlay';
  overlay.innerHTML = `<section class="mobile-confirm-dialog"><div class="confirm-symbol">!</div><h2>${esc(title)}</h2><p>${esc(message)}</p><div class="mobile-confirm-actions"><button class="btn btn-light" data-cancel>取消</button><button class="btn btn-primary" data-confirm>確定</button></div></section>`;
  document.body.appendChild(overlay);
  overlay.querySelector('[data-cancel]').onclick = () => overlay.remove();
  overlay.querySelector('[data-confirm]').onclick = () => {
    overlay.remove();
    onConfirm();
  };
}

// 每 10 秒更新一次，讓代簽、主持人改過的資料同步到手機；訪客填資料的畫面不用更新
function canRefresh() {
  return !document.hidden && !isSaving && !isLoading && !user.requiresProfile;
}

(async () => {
  const isReady = source === 'dev' ? await devLogin() : readSession();
  if (!isReady) {
    if (source !== 'dev')
      renderError('此頁面必須由 LINE 會議 QR Code 驗證後進入，請重新掃描 QR Code。');
    return;
  }
  await loadPage();
  setInterval(() => canRefresh() && loadPage(), 10000);
  document.addEventListener('visibilitychange', () => canRefresh() && loadPage());
})();
