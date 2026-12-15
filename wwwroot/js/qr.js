initShell();
(async () => {
  let meeting = null,
    isLoadingStats = false;
  const qrParams = new URLSearchParams(location.search),
    meetingNo = qrParams.get('no'),
    qrFrom = qrParams.get('from') === 'detail' ? 'detail' : 'today';
  if (qrFrom === 'detail') {
    backButton.href = `meeting-detail.html?no=${encodeURIComponent(meetingNo)}`;
    backButton.textContent = '返回會議資料';
  }
  async function refreshStats() {
    if (isLoadingStats) return;
    isLoadingStats = true;
    try {
      const result = await apiJson(`api/meetings/${encodeURIComponent(meetingNo)}/attendance`);
      // 固定名單會議只統計名單內的人，和簽到名單、會議資料頁的規則一致。
      const rows = meeting.walkIn ? result.rows : result.rows.filter((r) => r.source !== 'guest');
      signedInCount.textContent = rows.filter((x) => x.in).length;
      signedOutCount.textContent = rows.filter((x) => x.out).length;
      const summary = attendanceSummary(meeting, rows);
      expectedStat.hidden = summary.open;
      if (!summary.open) expectedCount.textContent = summary.expected;
    } catch {
    } finally {
      isLoadingStats = false;
    }
  }
  try {
    const r = await apiJson(`api/meetings/${encodeURIComponent(meetingNo)}`),
      m = r.meeting;
    meeting = m;
    title.textContent = m.name;
    if (m.relation !== 'host') throw new Error('您沒有權限查看此會議 QR Code。');
    qrImage.src = `api/qr-code/${encodeURIComponent(m.qrToken)}`;
    info.innerHTML = `<p><b>日期時間：</b>${esc(m.date)} ${esc(m.start)}-${esc(m.end)}</p><p><b>地點：</b>${esc(m.location || '無')}</p><p><b>主持人：</b>${esc(m.hosts.length ? m.hosts.join('、') : '無')}</p><p><b>備註：</b>${esc(m.note || '無')}</p>`;
    expectedStat.hidden = m.walkIn;
    const updateQrState = () => {
      const state = getAccess(m),
        { openAt, end } = meetingWindow(m),
        hm = (d) =>
          `${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`;
      qrNotice.textContent =
        state === 'closed'
          ? `本會議已於 ${hm(end)} 結束，無法再簽到。`
          : state === 'pending'
            ? `簽到將於 ${m.date === localDateString(openAt) ? '' : localDateString(openAt) + ' '}${hm(openAt)} 開放，可先列印或投影此 QR Code。`
            : '請使用 LINE 掃描 QR Code 完成簽到／簽退';
      qrNotice.classList.toggle('notice-muted', state === 'closed');
      qrImage.style.opacity = state === 'closed' ? '.35' : '';
      regenerateButton.hidden = state === 'closed';
    };
    // QR Code 外流時讓舊碼失效。舊碼與用舊碼進入的手機畫面都會失效，現場的人重新掃描即可。
    regenerateButton.addEventListener('click', async () => {
      if (
        !(await showConfirm(
          '重新產生後，舊的 QR Code（包含已列印或被拍照傳出去的）會立即失效，已掃碼但還沒簽退的人需要重新掃描。已完成的簽到不受影響。',
          { confirmText: '重新產生' },
        ))
      )
        return;
      regenerateButton.disabled = true;
      try {
        const result = await apiJson(
          `api/meetings/${encodeURIComponent(meetingNo)}/qr-code/regenerate`,
          {
            method: 'POST',
          },
        );
        m.qrToken = result.qrToken;
        qrImage.src = `api/qr-code/${encodeURIComponent(m.qrToken)}`;
        await showDialog('已產生新的 QR Code，舊的已失效。', { type: 'success' });
      } catch (e) {
        showDialog(e.message);
      } finally {
        regenerateButton.disabled = false;
      }
    });
    updateQrState();
    setInterval(updateQrState, 30000);
    if (m.relation === 'host') {
      listButton.style.display = 'inline-block';
      listButton.href = `attendance.html?no=${encodeURIComponent(m.meetingNo)}&from=qr&qrFrom=${qrFrom}`;
      await refreshStats();
      setInterval(refreshStats, 5000);
    }
  } catch (e) {
    info.textContent = e.message;
    qrImage.removeAttribute('src');
    showDialog(e.message);
  }
})();
