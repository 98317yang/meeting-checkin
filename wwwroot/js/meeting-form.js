initShell();
const form = document.querySelector('#meetingForm');
const user = getUser();
const editingNo = new URLSearchParams(location.search).get('no');
const selected = new Map();
const staffCache = new Map();
const roomSelect = document.querySelector('#room');
const customLocation = document.querySelector('#customLocation');
const participantChecklist = document.querySelector('#participantChecklist');
const participantDept = document.querySelector('#participantDept');
const selectedPeople = document.querySelector('#selectedPeople');
const selectedCount = document.querySelector('#selectedCount');
const walkIn = document.querySelector('#walkIn');
const departmentOptions = document.querySelector('#departmentOptions');
const meetingNote = document.querySelector('#meetingNote');
let isEndTimeEdited = false;
let departments = [];
let existing = null;

const hostControls = [
  [document.querySelector('#host1Dept'), document.querySelector('#host1'), false],
  [document.querySelector('#host2Dept'), document.querySelector('#host2'), true],
  [document.querySelector('#host3Dept'), document.querySelector('#host3'), true],
];

if (editingNo) {
  document.title = '修改會議';
  pageHeading.textContent = '修改會議';
  pageDescription.textContent = '修改完成後，系統將更新最後存檔時間。';
  submitButton.textContent = '儲存修改';
  cancelButton.href = `meeting-detail.html?no=${encodeURIComponent(editingNo)}`;
}

const deptLabel = (d) => `${d.departmentId} - ${d.department}`;
function deptCode(value) {
  const v = (value || '').trim();
  if (!v) return '';
  const exact = departments.find(
    (d) =>
      d.departmentId.toLowerCase() === v.toLowerCase() ||
      deptLabel(d).toLowerCase() === v.toLowerCase(),
  );
  if (exact) return exact.departmentId;
  const before = v.split(' - ')[0].trim();
  return departments.some((d) => d.departmentId.toLowerCase() === before.toLowerCase())
    ? before
    : '';
}
function setDeptInput(input, code) {
  const d = departments.find((x) => x.departmentId === code);
  input.value = d ? deptLabel(d) : code || '';
}
async function loadStaff(dept) {
  if (!dept) return [];
  if (!staffCache.has(dept))
    staffCache.set(dept, cachedApi(`api/users?departmentId=${encodeURIComponent(dept)}`));
  return await staffCache.get(dept);
}
async function fillHostPeople(deptInput, personSelect, optional = true, selectedEmpNo = '') {
  const dept = deptCode(deptInput.value);
  if (!dept) {
    personSelect.innerHTML = optional
      ? '<option value="">不指定</option>'
      : '<option value="">請先選擇單位</option>';
    return;
  }
  setDeptInput(deptInput, dept);
  const rows = await loadStaff(dept);
  personSelect.innerHTML =
    (optional ? '<option value="">不指定</option>' : '<option value="">請選擇人員</option>') +
    rows
      .map((x) => `<option value="${esc(x.empNo)}">${esc(x.name)}（${esc(x.empNo)}）</option>`)
      .join('');
  if (selectedEmpNo) personSelect.value = selectedEmpNo;
}
async function setHost(index, empNo) {
  if (!empNo) return;
  const [deptInput, personSelect, optional] = hostControls[index];
  const person = await cachedApi(`api/users/${encodeURIComponent(empNo)}`);
  setDeptInput(deptInput, person.departmentId);
  await fillHostPeople(deptInput, personSelect, optional, empNo);
}
function hostEmpNos() {
  return [host1.value, host2.value, host3.value].filter(Boolean);
}
async function renderSelected() {
  const hostSet = new Set(hostEmpNos());
  const hostRows = (
    await Promise.all(
      hostControls.map(async (control, i) => {
        const empNo = control[1].value;
        if (!empNo) return null;
        const rows = await loadStaff(deptCode(control[0].value));
        const person = rows.find((x) => x.empNo === empNo);
        return { ...(person || { empNo, name: empNo, department: '' }), hostIndex: i + 1 };
      }),
    )
  ).filter(Boolean);
  const manual = [...selected.values()].filter((x) => !hostSet.has(x.empNo));
  selectedCount.textContent = hostSet.size + manual.length;
  const hostHtml = hostRows.map(
    (x) =>
      `<span class="selected-chip host-chip"><small>主持人 ${x.hostIndex}</small>${esc(x.department || '未設定')}／${esc(x.name)}</span>`,
  );
  const manualHtml = manual.map(
    (x) =>
      `<span class="selected-chip"><small>院內</small>${esc(x.department || '未設定')}／${esc(x.name)}<button type="button" data-emp-no="${esc(x.empNo)}">×</button></span>`,
  );
  selectedPeople.innerHTML =
    hostHtml.length || manualHtml.length
      ? hostHtml.concat(manualHtml).join('')
      : '<span class="hint">尚未選擇人員</span>';
  selectedPeople.querySelectorAll('button[data-emp-no]').forEach(
    (b) =>
      (b.onclick = () => {
        selected.delete(b.dataset.empNo);
        renderSelected();
      }),
  );
}
let checklistRows = new Map();
function renderChecklist(rows, { showDept = false, emptyText = '此單位目前沒有可選人員' } = {}) {
  checklistRows = new Map(rows.map((x) => [x.empNo, x]));
  const taken = new Set([...selected.keys(), ...hostEmpNos()]);
  participantChecklist.innerHTML = rows.length
    ? rows
        .map((x) => {
          const isAdded = taken.has(x.empNo);
          return `<label class="participant-check-item${isAdded ? ' is-added' : ''}"><input type="checkbox" value="${esc(x.empNo)}"${isAdded ? ' disabled' : ''}><span>${esc(x.name)}（${esc(x.empNo)}）${showDept && x.department ? `<small> · ${esc(x.department)}</small>` : ''}${isAdded ? '<small> · 已在名單</small>' : ''}</span></label>`;
        })
        .join('')
    : `<span class="hint">${emptyText}</span>`;
}
async function loadParticipantChecklist() {
  const dept = deptCode(participantDept.value);
  if (!dept) {
    checklistRows = new Map();
    participantChecklist.innerHTML = '<span class="hint">請從下拉建議選擇完整單位</span>';
    return;
  }
  participantSearch.value = '';
  setDeptInput(participantDept, dept);
  renderChecklist(await loadStaff(dept));
}
let searchTimer = null,
  searchCount = 0;
function onParticipantSearch() {
  clearTimeout(searchTimer);
  searchTimer = setTimeout(async () => {
    const q = participantSearch.value.trim(),
      seq = ++searchCount;
    if (!q) {
      if (deptCode(participantDept.value)) loadParticipantChecklist();
      else {
        checklistRows = new Map();
        participantChecklist.innerHTML = '<span class="hint">請先選擇單位或輸入姓名搜尋</span>';
      }
      return;
    }
    participantDept.value = '';
    try {
      const rows = await apiJson(`api/users/search?q=${encodeURIComponent(q)}`);
      if (seq !== searchCount) return;
      renderChecklist(rows, { showDept: true, emptyText: '找不到符合的人員' });
    } catch (e) {
      notifyError(e.message);
    }
  }, 250);
}
function updateLocationControl() {
  const has = document.querySelector('input[name="hasLocation"]:checked')?.value === '1';
  roomSelect.hidden = !has;
  roomSelect.required = false;
  if (!has) {
    roomSelect.value = '';
    customLocation.hidden = true;
    customLocation.required = false;
    customLocation.value = '';
  } else {
    updateCustomLocation();
  }
}
function isCustomLocation() {
  return roomSelect.value === 'custom';
}
function updateCustomLocation() {
  const custom = isCustomLocation();
  customLocation.hidden = !custom;
  customLocation.required = custom;
  if (!custom) customLocation.value = '';
}
function addOneHour(value) {
  if (!/^\d{2}:\d{2}$/.test(value)) return '';
  const [h, m] = value.split(':').map(Number);
  const total = (h * 60 + m + 60) % (24 * 60);
  return (
    String(Math.floor(total / 60)).padStart(2, '0') + ':' + String(total % 60).padStart(2, '0')
  );
}

async function initialize() {
  try {
    const [rooms, depts] = await Promise.all([apiJson('api/rooms'), cachedApi('api/departments')]);
    departments = depts;
    roomSelect.innerHTML =
      '<option value="">請選擇地點</option>' +
      rooms.map((x) => `<option value="${esc(x.roomId)}">${esc(x.roomName)}</option>`).join('') +
      '<option value="custom">自行填寫</option>';
    roomSelect.onchange = updateCustomLocation;
    departmentOptions.innerHTML = departments
      .map((d) => `<option value="${esc(deptLabel(d))}"></option>`)
      .join('');
    for (const [input, person, opt] of hostControls) {
      input.addEventListener('change', async () => {
        await fillHostPeople(input, person, opt);
        await renderSelected();
      });
      person.addEventListener('change', renderSelected);
    }
    participantDept.addEventListener('change', loadParticipantChecklist);
    participantSearch.addEventListener('input', onParticipantSearch);
    document
      .querySelectorAll('input[name="hasLocation"]')
      .forEach((x) => (x.onchange = updateLocationControl));
    addParticipant.onclick = async () => {
      const checked = [
        ...participantChecklist.querySelectorAll('input[type="checkbox"]:checked'),
      ].map((x) => x.value);
      if (!checked.length) return notifyWarning('請至少勾選一位人員');
      let duplicate = false;
      for (const empNo of checked) {
        if (selected.has(empNo) || hostEmpNos().includes(empNo)) {
          duplicate = true;
          continue;
        }
        selected.set(empNo, checklistRows.get(empNo));
      }
      await renderSelected();
      renderChecklist([...checklistRows.values()], { showDept: !!participantSearch.value.trim() });
      if (duplicate) showDialog('部分人員已在本次會議名單中，系統未重複加入。');
    };
    meetingStart.addEventListener('change', () => {
      if (!isEndTimeEdited || !meetingEnd.value) meetingEnd.value = addOneHour(meetingStart.value);
    });
    meetingEnd.addEventListener('change', () => {
      isEndTimeEdited = true;
    });

    if (editingNo) {
      const result = await apiJson(`api/meetings/${encodeURIComponent(editingNo)}`);
      existing = result.meeting;
      if (existing.relation !== 'host') throw new Error('只有會議發起者可以修改會議');
      form.elements.name.value = existing.name;
      form.elements.subtitle.value = existing.subtitle;
      form.elements.date.value = existing.date;
      form.elements.start.value = existing.start;
      form.elements.end.value = existing.end;
      meetingNote.value = existing.note;
      walkIn.checked = existing.walkIn;
      document.querySelector(
        `input[name="hasLocation"][value="${existing.locationType ? '1' : '0'}"]`,
      ).checked = true;
      updateLocationControl();
      if (existing.locationType === 1) {
        roomSelect.value = existing.roomId;
      } else if (existing.locationType === 2) {
        roomSelect.value = 'custom';
        updateCustomLocation();
        customLocation.value = existing.location;
      }
      await Promise.all([
        setHost(0, existing.host1),
        setHost(1, existing.host2),
        setHost(2, existing.host3),
      ]);
      const currentHosts = new Set(hostEmpNos());
      result.participants
        .filter((x) => x.source === 'invited' && !currentHosts.has(x.empNo))
        .forEach((x) => selected.set(x.empNo, x));
      await renderSelected();
      // 依會議狀態鎖定欄位。後端也會檢查，這裡是讓使用者一開始就知道哪些不能改。
      const locks = [];
      if (existing.hasAttendance) {
        meetingDate.disabled = true;
        locks.push('已有人簽到，會議日期不能修改');
      }
      if (new Date(existing.endTime) < new Date()) {
        [
          host1Dept,
          host1,
          host2Dept,
          host2,
          host3Dept,
          host3,
          walkIn,
          participantDept,
          participantSearch,
          addParticipant,
        ].forEach((el) => {
          if (el) el.disabled = true;
        });
        participantChecklist.classList.add('disabled');
        selectedPeople.classList.add('disabled');
        locks.push('會議已結束，主持人、參與名單與開放設定不能修改');
      }
      if (locks.length) {
        const notice = document.createElement('div');
        notice.className = 'notice';
        notice.style.marginBottom = '16px';
        notice.textContent = locks.join('；') + '。';
        form.prepend(notice);
      }
    } else {
      form.elements.date.value = localDateString();
      updateLocationControl();
      // 主持人 1 預設是自己
      if (user.departmentId) {
        setDeptInput(hostControls[0][0], user.departmentId);
        await fillHostPeople(hostControls[0][0], hostControls[0][1], false, user.empNo);
      }
      await renderSelected();
    }
  } catch (e) {
    notifyError(e.message);
  }
}

if (typeof MaterialTimePicker === 'function') {
  MaterialTimePicker.attach('#meetingStart', { minuteStep: 5, title: '選擇會議開始時間' });
  MaterialTimePicker.attach('#meetingEnd', { minuteStep: 5, title: '選擇會議結束時間' });
}

form.onsubmit = async (event) => {
  event.preventDefault();
  const has = document.querySelector('input[name="hasLocation"]:checked')?.value === '1';
  const useCustomLocation = isCustomLocation();
  if (has && !useCustomLocation && !roomSelect.value) {
    notifyWarning('勾選有會議地點時，請選擇地點');
    return roomSelect.focus();
  }
  if (has && useCustomLocation && !customLocation.value.trim()) {
    notifyWarning('請輸入會議地點');
    return customLocation.focus();
  }
  if (!form.elements.start.value || !form.elements.end.value)
    return notifyWarning('請選擇會議開始及結束時間');
  if (form.elements.end.value <= form.elements.start.value)
    return notifyWarning('會議結束時間必須晚於開始時間');
  const hosts = hostEmpNos();
  if (!host1.value) return notifyWarning('請選擇主持人 1');
  if (new Set(hosts).size !== hosts.length) return notifyWarning('主持人不可重複');
  const payload = {
    name: meetingName.value.trim(),
    subtitle: meetingSubtitle.value.trim(),
    date: meetingDate.value,
    start: meetingStart.value,
    end: meetingEnd.value,
    locationType: !has ? 0 : useCustomLocation ? 2 : 1,
    roomId: has && !useCustomLocation ? roomSelect.value : null,
    location: has && useCustomLocation ? customLocation.value.trim() : null,
    host1: host1.value,
    host2: host2.value || null,
    host3: host3.value || null,
    note: meetingNote.value.trim(),
    participants: [...selected.keys()],
    walkIn: walkIn.checked,
    version: existing?.version || null,
  };
  submitButton.disabled = true;
  try {
    const result = await apiJson(
      editingNo ? `api/meetings/${encodeURIComponent(editingNo)}` : 'api/meetings',
      {
        method: editingNo ? 'PUT' : 'POST',
        body: JSON.stringify(payload),
      },
    );
    sessionStorage.setItem(
      'meetingFlash',
      editingNo ? '會議資料已更新' : `會議已建立，編號：${result.meetingNo}`,
    );
    location.href = `meeting-detail.html?no=${encodeURIComponent(result.meetingNo)}`;
  } catch (e) {
    notifyError(e.message);
    submitButton.disabled = false;
  }
};
initialize();
