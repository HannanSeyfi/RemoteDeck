(() => {
  const $ = selector => document.querySelector(selector);
  const filesTab = $('#files-tab'), controlTab = $('#control-tab');
  const input = $('#file-input'), uploads = $('#upload-list'), shared = $('#shared-list');
  const errorBox = $('#files-error'), message = $('#transfer-message');
  const jobs = [];
  let active = false, paired = false, polling = false, pollTimer = null;
  let maxFileBytes = 10 * 1024 ** 3, sharedSignature = null;

  function formatBytes(bytes) {
    if (bytes < 1024) return `${bytes} B`;
    const units = ['KB', 'MB', 'GB'];
    let value = bytes / 1024, index = 0;
    while (value >= 1024 && index < units.length - 1) { value /= 1024; index++; }
    return `${value.toFixed(value < 10 ? 1 : 0)} ${units[index]}`;
  }

  function showError(text) { errorBox.textContent = text; errorBox.hidden = !text; }

  function selectTab(tab) {
    const showFiles = tab === filesTab;
    filesTab.setAttribute('aria-selected', String(showFiles));
    controlTab.setAttribute('aria-selected', String(!showFiles));
    filesTab.tabIndex = showFiles ? 0 : -1;
    controlTab.tabIndex = showFiles ? -1 : 0;
    $('#files').hidden = !showFiles;
    $('#controls').hidden = showFiles;
    document.dispatchEvent(new CustomEvent('remotedeck-view-changed'));
    if (showFiles) refresh();
  }
  [filesTab, controlTab].forEach(tab => {
    tab.addEventListener('click', () => selectTab(tab));
    tab.addEventListener('keydown', event => {
      if (['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) {
        event.preventDefault();
        const target = event.key === 'Home' ? controlTab : event.key === 'End' ? filesTab : tab === filesTab ? controlTab : filesTab;
        selectTab(target); target.focus();
      }
    });
  });

  async function errorText(response, fallback) {
    try { return (await response.json()).error || fallback; }
    catch (error) { return fallback; }
  }

  async function refresh() {
    if (!paired || polling) return;
    polling = true;
    clearTimeout(pollTimer);
    try {
      const response = await fetch('/api/files', { cache: 'no-store', credentials: 'same-origin' });
      if (!response.ok) {
        $('#repair-device').hidden = response.status !== 401;
        if (response.status === 401 || response.status === 503) {
          $('#choose-files').disabled = true;
          shared.textContent = ''; sharedSignature = null;
          $('#shared-empty').hidden = false;
          $('#file-count').hidden = true;
        }
        throw new Error(await errorText(response, 'Cannot reach files on the laptop. Try Refresh.'));
      }
      const data = await response.json();
      maxFileBytes = data.maxFileBytes;
      $('#choose-files').disabled = false;
      $('#repair-device').hidden = true;
      showError('');
      document.dispatchEvent(new CustomEvent('remotedeck-files-status', { detail: { connected: true } }));
      renderShared(data.files);
    } catch (error) {
      document.dispatchEvent(new CustomEvent('remotedeck-files-status', { detail: { connected: false } }));
      showError(error.message || 'Cannot reach the laptop. Check your Wi-Fi.');
    }
    finally {
      polling = false;
      if (paired && !document.hidden) pollTimer = setTimeout(refresh, $('#files').hidden ? 15000 : 4000);
    }
  }

  function renderShared(files) {
    $('#file-count').textContent = String(files.length);
    $('#file-count').hidden = files.length === 0;
    $('#shared-empty').hidden = files.length > 0;
    const signature = JSON.stringify(files);
    if (signature === sharedSignature) return;
    sharedSignature = signature;
    shared.textContent = '';
    for (const file of files) {
      const row = document.createElement('li'); row.className = 'file-row';
      const info = document.createElement('div'); info.className = 'file-info';
      const name = document.createElement('p'); name.className = 'file-name'; name.textContent = file.name;
      const meta = document.createElement('p'); meta.className = 'file-meta';
      const expiry = new Date(file.expiresUtc).toLocaleString([], { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' });
      meta.textContent = `${formatBytes(file.size)} · Available until ${expiry}`;
      const actions = document.createElement('div'); actions.className = 'file-actions';
      const download = document.createElement('a'); download.className = 'file-action';
      download.href = file.downloadUrl; download.download = file.name; download.textContent = 'Download';
      download.setAttribute('aria-label', `Download ${file.name}`);
      download.addEventListener('click', () => { message.textContent = `Downloading ${file.name}. Check your browser’s downloads for progress.`; });
      const dismiss = document.createElement('button'); dismiss.type = 'button'; dismiss.className = 'file-dismiss';
      dismiss.textContent = '×'; dismiss.title = 'Remove from shared files'; dismiss.setAttribute('aria-label', `Dismiss ${file.name}`);
      dismiss.addEventListener('click', async () => {
        dismiss.disabled = true;
        try {
          const response = await fetch(`/api/files/${encodeURIComponent(file.id)}`, { method: 'DELETE', credentials: 'same-origin', headers: { 'X-RemoteDeck-Request': '1' } });
          if (!response.ok && response.status !== 404) throw new Error(await errorText(response, 'Could not dismiss this file.'));
          message.textContent = `${file.name} removed from shared files.`;
          await refresh();
        } catch (error) { showError(error.message); }
        finally { dismiss.disabled = false; }
      });
      info.append(name, meta); actions.append(download, dismiss); row.append(info, actions); shared.append(row);
    }
  }

  function updateQueue() {
    $('#upload-queue').hidden = jobs.length === 0;
    const remaining = jobs.filter(job => job.state === 'queued' || job.state === 'uploading').length;
    const complete = jobs.filter(job => job.state === 'done').length;
    $('#queue-status').textContent = remaining ? `${remaining} remaining · ${complete} sent` : `${complete} sent · ${jobs.length} total`;
    $('#clear-uploads').disabled = !jobs.some(job => ['done', 'failed', 'canceled'].includes(job.state));
  }

  function renderJob(job) {
    job.meta.className = `file-meta${job.state === 'done' ? ' success' : job.state === 'failed' ? ' failed' : ''}`;
    job.meta.textContent = job.detail;
    job.progress.hidden = job.state !== 'uploading';
    job.action.hidden = job.state === 'done' || job.file.size > maxFileBytes;
    job.action.textContent = job.state === 'failed' || job.state === 'canceled' ? 'Retry' : 'Cancel';
    job.action.setAttribute('aria-label', `${job.action.textContent} ${job.file.name}`);
    updateQueue();
  }

  function enqueue(fileList) {
    if ($('#choose-files').disabled) return;
    let rejected = 0;
    for (const file of Array.from(fileList)) {
      if (jobs.length >= 100) { rejected++; continue; }
      const row = document.createElement('li'); row.className = 'file-row';
      const info = document.createElement('div'); info.className = 'file-info';
      const name = document.createElement('p'); name.className = 'file-name'; name.textContent = file.name;
      const meta = document.createElement('p'); meta.className = 'file-meta';
      const progress = document.createElement('progress'); progress.className = 'upload-progress';
      progress.max = 100; progress.value = 0; progress.setAttribute('aria-label', `Upload progress for ${file.name}`);
      const action = document.createElement('button'); action.type = 'button'; action.className = 'file-action';
      const tooLarge = file.size > maxFileBytes;
      const job = { file, row, meta, progress, action, state: tooLarge ? 'failed' : 'queued', detail: tooLarge ? 'Too large. Maximum 10 GB per file.' : `${formatBytes(file.size)} · Queued`, xhr: null };
      action.addEventListener('click', () => {
        if (job.state === 'uploading') { if (job.xhr) job.xhr.abort(); }
        else if (job.state === 'queued') { job.state = 'canceled'; job.detail = 'Canceled'; renderJob(job); }
        else if (job.file.size <= maxFileBytes) { job.state = 'queued'; job.detail = `${formatBytes(file.size)} · Queued`; renderJob(job); pump(); }
      });
      info.append(name, meta, progress); row.append(info, action); uploads.append(row); jobs.push(job); renderJob(job);
    }
    if (rejected) showError('The queue holds 100 files. Clear finished uploads before adding more.');
    pump();
  }

  function upload(job) {
    return new Promise(resolve => {
      const xhr = new XMLHttpRequest();
      job.xhr = xhr; job.state = 'uploading'; job.detail = `${formatBytes(job.file.size)} · Starting…`; job.progress.value = 0;
      renderJob(job);
      const started = performance.now();
      xhr.open('POST', `/api/files/upload?name=${encodeURIComponent(job.file.name)}`);
      xhr.setRequestHeader('Content-Type', 'application/octet-stream');
      xhr.setRequestHeader('X-RemoteDeck-Request', '1');
      xhr.upload.addEventListener('progress', event => {
        const total = event.lengthComputable ? event.total : job.file.size;
        const percent = total ? Math.min(100, Math.round(event.loaded / total * 100)) : 100;
        const speed = event.loaded / Math.max(0.1, (performance.now() - started) / 1000);
        job.progress.value = percent;
        job.detail = percent === 100 ? 'Saving on laptop…' : `${percent}% · ${formatBytes(event.loaded)} / ${formatBytes(total)} · ${formatBytes(speed)}/s`;
        job.meta.textContent = job.detail;
      });
      const finish = (state, detail) => {
        job.xhr = null; job.state = state; job.detail = detail; renderJob(job); resolve();
      };
      xhr.addEventListener('load', () => {
        let data = {};
        try { data = JSON.parse(xhr.responseText); } catch (error) { /* Fall back to the HTTP error. */ }
        if (xhr.status === 200 && typeof data.name === 'string') {
          finish('done', `Sent · ${formatBytes(job.file.size)} · Saved as ${data.name}`);
          message.textContent = `${job.file.name} saved on the laptop.`;
        } else finish('failed', data.error || `Upload failed (${xhr.status}). Tap Retry.`);
      });
      xhr.addEventListener('error', () => finish('failed', 'Connection lost. Check your Wi-Fi, then tap Retry.'));
      xhr.addEventListener('abort', () => finish('canceled', 'Canceled'));
      try { xhr.send(job.file); }
      catch (error) { finish('failed', 'Could not read this file. Choose it again or tap Retry.'); }
    });
  }

  async function pump() {
    if (active) return;
    active = true;
    try {
      let job;
      while ((job = jobs.find(candidate => candidate.state === 'queued'))) await upload(job);
    } finally { active = false; updateQueue(); }
  }

  $('#choose-files').addEventListener('click', () => input.click());
  input.addEventListener('change', () => { enqueue(input.files); input.value = ''; });
  const drop = $('#upload-drop');
  drop.addEventListener('dragover', event => { event.preventDefault(); drop.classList.add('drag-over'); });
  drop.addEventListener('dragleave', event => { if (!drop.contains(event.relatedTarget)) drop.classList.remove('drag-over'); });
  drop.addEventListener('drop', event => {
    event.preventDefault(); drop.classList.remove('drag-over');
    enqueue(event.dataTransfer.files);
  });
  document.addEventListener('dragover', event => event.preventDefault());
  document.addEventListener('drop', event => event.preventDefault());
  $('#clear-uploads').addEventListener('click', () => {
    for (let index = jobs.length - 1; index >= 0; index--) {
      if (['done', 'failed', 'canceled'].includes(jobs[index].state)) {
        jobs[index].row.remove(); jobs.splice(index, 1);
      }
    }
    updateQueue();
  });
  $('#refresh-files').addEventListener('click', refresh);
  $('#repair-device').addEventListener('click', () => {
    paired = false; clearTimeout(pollTimer);
    document.dispatchEvent(new CustomEvent('remotedeck-unpaired'));
  });
  document.addEventListener('remotedeck-paired', () => { paired = true; refresh(); });
  document.addEventListener('visibilitychange', () => { clearTimeout(pollTimer); if (!document.hidden) refresh(); });
  window.addEventListener('online', refresh);
  window.addEventListener('beforeunload', event => {
    if (jobs.some(job => job.state === 'uploading' || job.state === 'queued')) {
      event.preventDefault(); event.returnValue = '';
    }
  });
})();
