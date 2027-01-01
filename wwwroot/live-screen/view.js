(() => {
  const find = id => document.getElementById(id);
  const toggle = find('live-toggle');
  const notice = find('live-notice');
  const viewer = find('live-view');
  const surface = find('live-surface');
  const canvas = find('live-image');
  const display = canvas.getContext('2d', { alpha: false });
  const status = find('live-status');
  const settingsButton = find('live-settings');
  const settingsArea = find('live-settings-area');
  const toolbar = find('live-toolbar');
  const fullscreenButton = find('live-fullscreen');
  const soundButton = find('live-sound');
  const volume = find('live-volume');
  const audioError = find('live-audio-error');
  let listening = null;
  const rotateButton = find('live-rotate');
  const fitButton = find('live-fit');
  const resetButton = find('live-reset');
  const lockButton = find('live-lock');
  const quality = find('live-quality');
  const frameRate = find('live-fps');
  const displayPicker = find('live-display');
  const displayControl = displayPicker.closest('.live-picker') || displayPicker;
  const nativePointers = typeof window.PointerEvent === 'function' && typeof surface.setPointerCapture === 'function';
  const speedButton = find('live-speed-button');
  const speedPanel = find('live-speed-panel');
  const speed = find('live-speed');
  const controlsButton = find('live-controls');
  const drawer = find('live-drawer');
  const actions = find('remote-actions');
  const trackpadButton = find('live-trackpad');
  const trackpadPanel = find('live-trackpad-panel');
  const pointerSpeed = find('pointer-speed');
  const keyboard = find('live-type');
  const keyboardButton = find('live-keyboard');
  const textInput = find('live-text');
  const orientation = matchMedia('(orientation: portrait)');
  const pointers = new Map();
  const base = { canvas: document.createElement('canvas'), region: null };
  const detail = { canvas: document.createElement('canvas'), region: null };
  const dimensions = { width: 0, height: 0 };
  const center = { x: .5, y: .5 };
  const gearPosition = { x: 1, y: 0 };
  const clamp = (value, lo, hi) => Math.min(hi, Math.max(lo, value));
  const historyKey = 'remoteDeckFullscreen';
  const rightClickHold = 1000;
  const dragThreshold = 8;
  let connection = null;
  let openingStream = false;
  let frameTimer = null;
  let viewportTimer = null;
  let lastSettings = '';
  let cursor = null;
  let ready = false;
  let full = false;
  let nativeFull = false;
  let landscape = false;
  let fill = false;
  let zoom = 1;
  let viewLocked = false;
  let gesture = null;
  let repaint = null;
  let activeDisplay = null;
  let requestedDisplay = null;
  let displaySelection = 0;
  let activeGeneration = 0;
  let pointerMotion = null;
  let motionFrame = null;
  let gearDrag = null;
  let suppressGearClick = false;
  const responseTimes = [76, 54, 34, 17, 0];
  try {
    const savedSpeed = localStorage.getItem('remoteDeckTouchSpeed');
    if (savedSpeed && /^[1-5]$/.test(savedSpeed)) speed.value = savedSpeed;
    const savedFrameRate = localStorage.getItem('remoteDeckFrameRate');
    if (frameRate && ['', '15', '30', '60'].includes(savedFrameRate)) frameRate.value = savedFrameRate;
    const savedGear = JSON.parse(localStorage.getItem('remoteDeckSettingsPosition'));
    if (savedGear && Number.isFinite(savedGear.x) && Number.isFinite(savedGear.y)) {
      gearPosition.x = clamp(savedGear.x, 0, 1);
      gearPosition.y = clamp(savedGear.y, 0, 1);
    }
  } catch (error) { /* The browser can restrict storage. */ }

  function showStatus(message) {
    status.textContent = message;
    status.hidden = !message;
  }

  function watchStream(activeConnection) {
    clearTimeout(frameTimer);
    frameTimer = setTimeout(() => {
      if (connection !== activeConnection) return;
      ready = false;
      cancelGesture();
      showStatus('Waiting for the laptop…');
    }, 1800);
  }

  function stopListening(message = '') {
    const previous = listening;
    listening = null;
    soundButton.setAttribute('aria-pressed', 'false');
    volume.hidden = true;
    audioError.textContent = message;
    audioError.hidden = !message;
    if (!previous) return;
    if (previous.socket) previous.socket.close();
    previous.context.close().catch(() => {});
  }

  function playPacket(player, data) {
    const { context, gain, rate, channels } = player;
    if (context.state !== 'running') return;
    const samples = new Int16Array(data);
    const frames = samples.length / channels;
    const buffer = context.createBuffer(Math.min(2, channels), frames, rate);
    for (let channel = 0; channel < buffer.numberOfChannels; channel++) {
      const output = buffer.getChannelData(channel);
      for (let i = 0; i < frames; i++) output[i] = samples[i * channels + channel] / 32768;
    }
    // Schedule adjacent packets together, dropping excess backlog after a network stall.
    if (player.next > context.currentTime + .35) return;
    if (player.next < context.currentTime) player.next = context.currentTime + .06;
    const source = context.createBufferSource();
    source.buffer = buffer;
    source.connect(gain);
    source.start(player.next);
    player.next += buffer.duration;
  }

  soundButton.addEventListener('click', async () => {
    if (listening) return stopListening();
    if (!connection || !ready) return;
    const session = controlSessionId;
    let player;
    const failed = () => stopListening('Sound unavailable. Tap the speaker to retry.');
    try {
      const Audio = window.AudioContext || window.webkitAudioContext;
      const context = new Audio();
      player = { context, gain: context.createGain(), next: 0 };
      listening = player;
      player.gain.gain.value = volume.value / 100;
      player.gain.connect(context.destination);
      soundButton.setAttribute('aria-pressed', 'true');
      volume.hidden = false;
      audioError.hidden = true;
      await context.resume();
      if (listening !== player) return;
      const ticket = await requestSocketProtocol(session);
      if (listening !== player) return;
      const socket = openRemoteSocket('/ws/live-audio?session=' + encodeURIComponent(session), ticket);
      player.socket = socket;
      socket.binaryType = 'arraybuffer';
      socket.onmessage = event => {
        if (listening !== player) return;
        try {
          if (typeof event.data === 'string') {
            const format = JSON.parse(event.data);
            player.rate = format.rate;
            player.channels = format.channels;
          } else playPacket(player, event.data);
        } catch (error) { failed(); }
      };
      socket.onclose = () => {
        if (listening === player) failed();
      };
    } catch (error) {
      if (!player || listening === player) failed();
    }
  });

  volume.addEventListener('input', () => {
    if (listening) listening.gain.gain.value = volume.value / 100;
  });

  async function start() {
    if (!controlSessionId || connection || openingStream) return;
    const session = controlSessionId;
    openingStream = true;
    let activeConnection;
    try {
      const ticket = await requestSocketProtocol(session);
      if (session !== controlSessionId || controlsSection.hidden) return;
      activeConnection = openRemoteSocket('/ws/live-screen?session=' + encodeURIComponent(session), ticket);
    } catch (error) {
      notice.textContent = 'Could not start Live Screen. Tap to try again.';
      return;
    } finally {
      openingStream = false;
    }
    releaseDragToggle();
    notice.textContent = '';
    drawer.appendChild(actions);
    viewer.hidden = false;
    if (trackpadPanel) {
      resetTrackpadGesture();
      trackpadPanel.appendChild(touchpad);
      trackpadPanel.appendChild(pointerSpeed);
    } else {
      touchpad.hidden = true;
      pointerSpeed.hidden = true;
    }
    toggle.setAttribute('aria-pressed', 'true');
    showStatus('Starting Live Screen…');
    activeConnection.binaryType = 'arraybuffer';
    connection = activeConnection;
    lastSettings = '';
    activeConnection.addEventListener('open', updateSettings);
    activeConnection.addEventListener('message', async event => {
      if (connection !== activeConnection) return;
      if (event.data === 'paused') {
        stopListening();
        soundButton.disabled = true;
        clearTimeout(frameTimer);
        ready = false;
        cancelGesture();
        showStatus('Live Screen paused. Unlock the laptop to continue.');
        return;
      }
      if (typeof event.data === 'string') {
        const message = JSON.parse(event.data);
        if (message.type === 'displays' && message.selection === displaySelection) showDisplays(message);
        return;
      }
      if (!(event.data instanceof ArrayBuffer)) return;
      try {
        const generation = activeGeneration;
        const sequence = generation
          ? await presentFrame(event.data, activeConnection, generation)
          : new DataView(event.data).getInt32(0, true);
        if (connection !== activeConnection) return;
        if (generation && generation === activeGeneration) {
          ready = true;
          soundButton.disabled = false;
          showStatus('');
          watchStream(activeConnection);
        }
        activeConnection.send(JSON.stringify({ ack: sequence }));
      } catch (error) {
        if (connection === activeConnection) stop('The live image could not be displayed. Tap Live Screen to try again.');
      }
    });
    activeConnection.addEventListener('close', () => {
      if (connection === activeConnection) {
        stop(ready ? 'Live Screen stopped.' : 'Could not start Live Screen. Tap to try again.');
      }
    });
    watchStream(activeConnection);
    updateViewport();
  }

  function stop(message = '') {
    if (!connection) return;
    stopListening();
    soundButton.disabled = true;
    const oldConnection = connection;
    connection = null;
    cancelGesture();
    releaseDragToggle();
    oldConnection.close();
    exitFullScreen();
    setSettings(false);
    setViewLocked(false);
    if (trackpadPanel) {
      viewer.parentNode.insertBefore(touchpad, viewer);
      viewer.parentNode.insertBefore(pointerSpeed, viewer.nextSibling);
    }
    pointerSpeed.parentNode.insertBefore(actions, pointerSpeed.nextSibling);
    viewer.hidden = true;
    touchpad.hidden = false;
    pointerSpeed.hidden = false;
    toggle.setAttribute('aria-pressed', 'false');
    notice.textContent = message;
    clearTimeout(frameTimer);
    clearTimeout(viewportTimer);
    activeDisplay = requestedDisplay = null;
    displaySelection = activeGeneration = 0;
    displayControl.hidden = true;
    displayPicker.textContent = '';
    resetImage();
  }

  function resetImage() {
    [base, detail].forEach(layer => {
      layer.region = null;
      layer.canvas.width = 0;
      layer.canvas.height = 0;
    });
    dimensions.width = dimensions.height = 0;
    ready = false;
    fill = false;
    zoom = 1;
    center.x = center.y = .5;
    cursor = null;
    updateZoomControls();
    display.setTransform(1, 0, 0, 1, 0, 0);
    display.fillStyle = '#0d0f13';
    display.fillRect(0, 0, canvas.width, canvas.height);
  }

  function showDisplays(message) {
    displayPicker.textContent = '';
    message.displays.forEach(item => displayPicker.appendChild(new Option(item.label, item.id)));
    displayControl.hidden = message.displays.length < 2;
    displayPicker.value = message.active || '';
    updatePickerHint(displayPicker);
    if (activeGeneration !== message.generation) {
      cancelGesture();
      resetImage();
      activeDisplay = message.active;
      activeGeneration = activeDisplay ? message.generation : 0;
      if (activeDisplay) {
        showStatus('Starting display…');
        watchStream(connection);
      } else {
        clearTimeout(frameTimer);
        showStatus('Waiting for a display…');
      }
    }
    if (requestedDisplay && !message.displays.some(item => item.id === requestedDisplay)) {
      requestedDisplay = null;
      updateSettings();
    }
  }

  async function decodeImage(bytes) {
    const blob = new Blob([bytes], { type: 'image/jpeg' });
    if (typeof createImageBitmap === 'function') {
      try { return await createImageBitmap(blob); } catch (error) { /* Use browser image decoding. */ }
    }
    const url = URL.createObjectURL(blob);
    const image = new Image();
    try {
      await new Promise((resolve, reject) => {
        image.onload = resolve;
        image.onerror = reject;
        image.src = url;
      });
      return image;
    } finally { URL.revokeObjectURL(url); }
  }

  async function presentFrame(buffer, activeConnection, generation) {
    // Twelve little-endian integers followed by JPEG patches at their frame coordinates.
    const header = new DataView(buffer);
    const fields = Array.from({ length: 12 }, (_, index) => header.getInt32(index * 4, true));
    const [sequence, desktopWidth, desktopHeight, x, y, width, height, imageWidth, imageHeight, cursorX, cursorY, count] = fields;
    const patches = [];
    let offset = 48;
    for (let i = 0; i < count; i++) {
      const left = header.getInt32(offset, true);
      const top = header.getInt32(offset + 4, true);
      const length = header.getInt32(offset + 8, true);
      offset += 12;
      patches.push({ left, top, bytes: new Uint8Array(buffer, offset, length) });
      offset += length;
    }
    const images = await Promise.all(patches.map(async patch => {
      try { return await decodeImage(patch.bytes); }
      catch (error) { return null; }
    }));
    try {
      if (connection !== activeConnection || generation !== activeGeneration) return sequence;
      if (images.some(image => !image)) throw new Error('Invalid live image');
      if (dimensions.width !== desktopWidth || dimensions.height !== desktopHeight) {
        dimensions.width = desktopWidth;
        dimensions.height = desktopHeight;
        base.region = detail.region = null;
        scheduleSettings();
      }
      const fullDesktop = x === 0 && y === 0 && width === desktopWidth && height === desktopHeight;
      const layer = fullDesktop ? base : detail;
      if (layer.canvas.width !== imageWidth || layer.canvas.height !== imageHeight) {
        layer.canvas.width = imageWidth;
        layer.canvas.height = imageHeight;
      }
      layer.region = { x, y, width, height };
      if (fullDesktop) detail.region = null;
      const destination = layer.canvas.getContext('2d', { alpha: false });
      patches.forEach((patch, index) => destination.drawImage(images[index], patch.left, patch.top));
      cursor = cursorX < 0 || cursorY < 0 ? null : { x: cursorX, y: cursorY };
      render();
      return sequence;
    } finally {
      images.forEach(image => { if (image && typeof image.close === 'function') image.close(); });
    }
  }

  function geometry() {
    const width = surface.clientWidth;
    const height = surface.clientHeight;
    const rotated = full && landscape && orientation.matches;
    const viewWidth = rotated ? height : width;
    const viewHeight = rotated ? width : height;
    if (!width || !height || !dimensions.width || !dimensions.height) return null;
    const scaleToWidth = viewWidth / dimensions.width;
    const scaleToHeight = viewHeight / dimensions.height;
    const scale = (fill ? Math.max(scaleToWidth, scaleToHeight) : Math.min(scaleToWidth, scaleToHeight)) * zoom;
    const pictureWidth = dimensions.width * scale;
    const pictureHeight = dimensions.height * scale;
    const edgeX = Math.min(.5, viewWidth / pictureWidth / 2);
    const edgeY = Math.min(.5, viewHeight / pictureHeight / 2);
    center.x = clamp(center.x, edgeX, 1 - edgeX);
    center.y = clamp(center.y, edgeY, 1 - edgeY);
    return { width, height, rotated, viewWidth, viewHeight, scale, pictureWidth, pictureHeight,
      left: viewWidth / 2 - center.x * pictureWidth, top: viewHeight / 2 - center.y * pictureHeight };
  }

  function render() {
    const view = geometry();
    if (!view) return;
    const ratio = Math.min(2, window.devicePixelRatio || 1);
    const pixelsWide = Math.round(view.width * ratio);
    const pixelsHigh = Math.round(view.height * ratio);
    if (canvas.width !== pixelsWide || canvas.height !== pixelsHigh) {
      canvas.width = pixelsWide;
      canvas.height = pixelsHigh;
    }
    display.setTransform(ratio, 0, 0, ratio, 0, 0);
    display.fillStyle = '#0d0f13';
    display.fillRect(0, 0, view.width, view.height);
    if (view.rotated) {
      display.translate(view.width, 0);
      display.rotate(Math.PI / 2);
    }
    for (const layer of [base, detail]) {
      if (!layer.region) continue;
      const { x, y, width, height } = layer.region;
      display.drawImage(layer.canvas, view.left + x * view.scale, view.top + y * view.scale, width * view.scale, height * view.scale);
    }
    if (cursor) {
      display.setTransform(ratio, 0, 0, ratio, 0, 0);
      const x = view.left + cursor.x * view.scale;
      const y = view.top + cursor.y * view.scale;
      display.translate(view.rotated ? view.width - y : x, view.rotated ? x : y);
      display.beginPath();
      display.moveTo(0, 0);
      display.lineTo(0, 15);
      display.lineTo(4, 11);
      display.lineTo(7, 17);
      display.lineTo(10, 15);
      display.lineTo(7, 9);
      display.lineTo(13, 9);
      display.closePath();
      display.strokeStyle = '#141821';
      display.lineWidth = 1.8;
      display.stroke();
      display.fillStyle = '#fff';
      display.fill();
    }
  }

  function paintSoon() {
    if (repaint !== null) return;
    repaint = requestAnimationFrame(() => {
      repaint = null;
      render();
    });
  }

  function scheduleSettings() {
    clearTimeout(viewportTimer);
    viewportTimer = setTimeout(updateSettings, 150);
  }

  function updateSettings() {
    if (!connection || connection.readyState !== WebSocket.OPEN) return;
    const view = geometry();
    let region = null;
    if (view) {
      const x = clamp(-view.left / view.pictureWidth, 0, 1);
      const y = clamp(-view.top / view.pictureHeight, 0, 1);
      const right = clamp((view.viewWidth - view.left) / view.pictureWidth, 0, 1);
      const bottom = clamp((view.viewHeight - view.top) / view.pictureHeight, 0, 1);
      if ((right - x) * (bottom - y) < .68) {
        const padX = (right - x) * .07;
        const padY = (bottom - y) * .07;
        const left = Math.max(0, x - padX);
        const top = Math.max(0, y - padY);
        region = [left, top, Math.min(1, right + padX) - left, Math.min(1, bottom + padY) - top]
          .map(value => Number(value.toFixed(4)));
      }
    }
    const fps = frameRate && frameRate.value ? Number(frameRate.value) : null;
    const settings = JSON.stringify({ quality: quality.value, fps, region, display: requestedDisplay, selection: displaySelection });
    if (lastSettings === settings) return;
    lastSettings = settings;
    connection.send(settings);
  }

  function viewPoint(point, view) {
    const bounds = surface.getBoundingClientRect();
    const x = point.x - bounds.left;
    const y = point.y - bounds.top;
    return view.rotated ? { x: y, y: view.width - x } : { x, y };
  }

  function desktopPoint(point, view) {
    const local = viewPoint(point, view);
    return { x: (local.x - view.left) / view.pictureWidth, y: (local.y - view.top) / view.pictureHeight };
  }

  function sendPointer(point, action, button = 'left', allowOutside = false, delta = 0) {
    const view = geometry();
    if (!ready || !view || !activeDisplay) return false;
    const hit = desktopPoint(point, view);
    if (!allowOutside && (hit.x < 0 || hit.x > 1 || hit.y < 0 || hit.y > 1)) return false;
    return send({
      type: 'screenPointer', action, button, delta, display: activeDisplay, generation: activeGeneration,
      x: Math.round(clamp(hit.x, 0, 1) * 65535),
      y: Math.round(clamp(hit.y, 0, 1) * 65535)
    });
  }

  function updateZoomControls() {
    if (!fitButton.firstElementChild) fitButton.textContent = fill ? 'Fill' : 'Fit';
    fitButton.setAttribute('aria-pressed', String(fill));
    fitButton.title = fill ? 'Fit entire display' : 'Fill viewer';
    resetButton.hidden = zoom === 1 && !fill;
  }

  function setViewLocked(locked) {
    viewLocked = locked;
    if (lockButton) {
      lockButton.setAttribute('aria-pressed', String(locked));
      lockButton.title = locked ? 'Unlock View' : 'Lock View';
    }
  }

  function updatePickerHint(picker) {
    const wrapper = picker.closest('.live-picker');
    const selected = picker.selectedOptions[0];
    if (wrapper && selected) wrapper.title = picker.getAttribute('aria-label') + ' · ' + selected.textContent;
  }

  function placeDesktopPoint(anchor, target) {
    const view = geometry();
    if (!view) return;
    const local = viewPoint(target, view);
    center.x = anchor.x - (local.x - view.viewWidth / 2) / view.pictureWidth;
    center.y = anchor.y - (local.y - view.viewHeight / 2) / view.pictureHeight;
    updateZoomControls();
    paintSoon();
    scheduleSettings();
  }

  const pointOf = event => ({ x: event.clientX, y: event.clientY });
  const distance = (a, b) => Math.hypot(a.x - b.x, a.y - b.y);
  const midpoint = (a, b) => ({ x: (a.x + b.x) / 2, y: (a.y + b.y) / 2 });

  function onPointer(element, type, handle) {
    if (nativePointers) {
      element.addEventListener(type, handle);
      return;
    }
    const touchType = { pointerdown: 'touchstart', pointermove: 'touchmove', pointerup: 'touchend', pointercancel: 'touchcancel' }[type];
    if (!touchType) return;

    // Older Safari delivers each contact through Touch Events.
    element.addEventListener(touchType, event => {
      const preventDefault = () => { if (event.cancelable) event.preventDefault(); };
      preventDefault();
      event.stopPropagation();
      for (let index = 0; index < event.changedTouches.length; index++) {
        const touch = event.changedTouches[index];
        if (!element.contains(touch.target)) continue;
        handle({
          type, pointerId: touch.identifier, pointerType: 'touch', button: 0,
          clientX: touch.clientX, clientY: touch.clientY, timeStamp: event.timeStamp,
          preventDefault, stopPropagation: () => event.stopPropagation()
        });
      }
    }, { passive: false });
  }

  function clearMotion(release = false) {
    if (motionFrame !== null) cancelAnimationFrame(motionFrame);
    if (release || (pointerMotion && pointerMotion.release)) send({ type: 'button', button: 'left', state: 'up' });
    pointerMotion = null;
    motionFrame = null;
  }

  function movePointer(point, finishing = false, release = false) {
    if (!pointerMotion) {
      const start = gesture ? gesture.start : point;
      pointerMotion = { point: start, sent: start, time: performance.now() };
    }
    pointerMotion.target = point;
    if (finishing) {
      pointerMotion.deadline = performance.now() + 72;
      pointerMotion.release = release;
    }
    if (motionFrame === null) motionFrame = requestAnimationFrame(animatePointer);
  }

  function animatePointer(now) {
    motionFrame = null;
    const motion = pointerMotion;
    if (!motion) return;
    if (!ready) { clearMotion(gesture && gesture.down); return; }
    const response = responseTimes[Number(speed.value) - 1];
    const responseTime = motion.deadline ? Math.min(18, response) : response;
    const elapsed = Math.min(40, Math.max(1, now - motion.time));
    const blend = responseTime ? 1 - Math.exp(-elapsed / responseTime) : 1;
    let next = {
      x: motion.point.x + (motion.target.x - motion.point.x) * blend,
      y: motion.point.y + (motion.target.y - motion.point.y) * blend
    };
    const reached = distance(next, motion.target) < .4 || (motion.deadline && now >= motion.deadline);
    if (reached) next = motion.target;
    if (distance(next, motion.sent) >= .25 || (motion.deadline && reached)) {
      sendPointer(next, 'move', 'left', true);
      motion.sent = next;
    }
    motion.point = next;
    motion.time = now;
    if (!reached) motionFrame = requestAnimationFrame(animatePointer);
    else if (motion.deadline) clearMotion();
  }

  function cancelGesture() {
    if (gesture) clearTimeout(gesture.holdTimer);
    clearMotion(gesture && gesture.down);
    gesture = null;
    if (nativePointers) {
      for (const id of pointers.keys()) {
        if (surface.hasPointerCapture(id)) surface.releasePointerCapture(id);
      }
    }
    pointers.clear();
  }

  onPointer(surface, 'pointerdown', event => {
    const view = geometry();
    if (!ready || !view || pointers.size >= 2 || event.button > 2) return;
    event.preventDefault();
    if (nativePointers) surface.setPointerCapture(event.pointerId);
    const point = pointOf(event);
    pointers.set(event.pointerId, point);
    if (pointers.size === 1) {
      clearMotion();
      const press = { mode: 'single', start: point, button: event.button };
      gesture = press;
      if (press.button === 0 && !dragEnabled && (event.pointerType === 'touch' || event.pointerType === 'pen')) {
        press.startedAt = event.timeStamp;
        press.holdTimer = setTimeout(() => {
          if (gesture !== press || !pointers.has(event.pointerId) || dragEnabled) return;
          press.mode = 'held';
          sendPointer(press.start, 'click', 'right');
        }, rightClickHold);
      }
      return;
    }
    if (gesture) clearTimeout(gesture.holdTimer);
    clearMotion(gesture && gesture.down);
    const [a, b] = pointers.values();
    const mid = midpoint(a, b);
    gesture = { mode: 'undecided', span: Math.max(1, distance(a, b)), start: mid,
      anchor: desktopPoint(mid, view), previous: viewPoint(mid, view), initialZoom: zoom };
  });

  onPointer(surface, 'pointermove', event => {
    if (!gesture || !pointers.has(event.pointerId)) return;
    const point = pointOf(event);
    pointers.set(event.pointerId, point);
    if (gesture.mode === 'single') {
      if (!gesture.moved && distance(gesture.start, point) > dragThreshold) {
        gesture.moved = true;
        clearTimeout(gesture.holdTimer);
        if (!dragEnabled && gesture.button === 0) gesture.down = sendPointer(gesture.start, 'down');
      }
      if (dragEnabled && gesture.button === 0) {
        movePointer(point);
        return;
      }
      if (gesture.down) movePointer(point);
      return;
    }
    if (pointers.size !== 2) return;
    const [a, b] = pointers.values();
    const span = Math.max(1, distance(a, b));
    const mid = midpoint(a, b);
    if (gesture.mode === 'undecided') {
      if (!viewLocked && Math.abs(span - gesture.span) > 7) gesture.mode = 'zoom';
      else if (distance(mid, gesture.start) > 8) gesture.mode = !viewLocked && (zoom > 1 || fill) ? 'pan' : 'scroll';
    }
    if (gesture.mode === 'zoom' || gesture.mode === 'pan') {
      if (gesture.mode === 'zoom') zoom = clamp(gesture.initialZoom * span / gesture.span, 1, 6);
      placeDesktopPoint(gesture.anchor, mid);
    } else if (gesture.mode === 'scroll') {
      const view = geometry();
      if (!view) return;
      const local = viewPoint(mid, view);
      const delta = Math.round((gesture.previous.y - local.y) * (2 + Number(speed.value) * 2));
      if (delta) sendPointer(mid, 'scroll', 'left', true, delta);
      gesture.previous = local;
    }
  });

  onPointer(surface, 'pointerup', event => {
    if (!pointers.delete(event.pointerId) || !gesture) return;
    clearTimeout(gesture.holdTimer);
    const point = pointOf(event);
    if (gesture.mode === 'single') {
      if (gesture.down) {
        movePointer(point, true, true);
      } else if (dragEnabled && pointerMotion) {
        movePointer(point, true);
      } else if (!gesture.moved && distance(gesture.start, point) <= dragThreshold) {
        const held = !dragEnabled && gesture.startedAt !== undefined
          && event.timeStamp - gesture.startedAt >= rightClickHold;
        const button = held || gesture.button === 2 ? 'right' : gesture.button === 1 ? 'middle' : 'left';
        sendPointer(held ? gesture.start : point, dragEnabled && gesture.button === 0 ? 'move' : 'click', button);
      }
    }
    if (!pointers.size) { gesture = null; scheduleSettings(); }
  });
  onPointer(surface, 'pointercancel', cancelGesture);
  onPointer(surface, 'lostpointercapture', event => {
    if (pointers.has(event.pointerId)) cancelGesture();
  });
  surface.addEventListener('contextmenu', event => event.preventDefault());
  surface.addEventListener('wheel', event => {
    if (!ready) return;
    event.preventDefault();
    const view = geometry();
    if (!view) return;
    const point = pointOf(event);
    if (event.ctrlKey) {
      if (viewLocked) return;
      const anchor = desktopPoint(point, view);
      zoom = clamp(zoom * Math.exp(-event.deltaY * .008), 1, 6);
      placeDesktopPoint(anchor, point);
    } else {
      sendPointer(point, 'scroll', 'left', false, Math.round(-event.deltaY * (event.deltaMode === 1 ? 40 : 2)));
    }
  }, { passive: false });

  function updatePanels() {
    viewer.classList.toggle('live-typing', !keyboard.hidden);
    updateViewport();
  }

  function revealTextInput() {
    textInput.scrollIntoView(window.visualViewport ? { block: 'nearest' } : false);
  }

  function setKeyboard(open) {
    keyboard.hidden = !open;
    keyboardButton.setAttribute('aria-expanded', String(open));
    if (open) {
      textInput.focus({ preventScroll: true });
      if (!full) requestAnimationFrame(revealTextInput);
    }
    else textInput.blur();
    updatePanels();
  }

  function setDrawer(open) {
    drawer.hidden = !open;
    controlsButton.setAttribute('aria-expanded', String(open));
    updatePanels();
  }

  function setSpeedPanel(open) {
    speedPanel.hidden = !open;
    speedButton.setAttribute('aria-expanded', String(open));
    updatePanels();
  }

  function setTrackpad(open) {
    trackpadPanel.hidden = !open;
    trackpadButton.setAttribute('aria-expanded', String(open));
    if (!open) resetTrackpadGesture();
    updatePanels();
  }

  function closePanels(except) {
    const panels = [[drawer, setDrawer], [keyboard, setKeyboard], [speedPanel, setSpeedPanel], [trackpadPanel, setTrackpad]];
    for (const [panel, setOpen] of panels) {
      if (panel && panel !== except && !panel.hidden) setOpen(false);
    }
  }

  function togglePanel(panel, setOpen) {
    const open = panel.hidden;
    if (open) closePanels(panel);
    setOpen(open);
  }

  function setSettings(open) {
    const label = (open ? 'Hide' : 'Show') + ' Live Screen controls';
    settingsButton.setAttribute('aria-label', label);
    settingsButton.setAttribute('aria-expanded', String(open));
    settingsButton.title = settingsArea ? label + ' · Drag to move' : label;
    if (!open && viewer.contains(document.activeElement)) settingsButton.focus({ preventScroll: true });
    toolbar.hidden = !open;
    if (!open) closePanels();
    updateViewport();
  }

  function moveGear(x, y) {
    gearPosition.x = clamp(x, 0, 1);
    gearPosition.y = clamp(y, 0, 1);
    positionGear();
  }

  function positionGear() {
    if (!settingsArea || viewer.hidden) return;
    const width = Math.max(0, settingsArea.clientWidth - settingsButton.offsetWidth);
    const height = Math.max(0, settingsArea.clientHeight - settingsButton.offsetHeight);
    settingsButton.style.setProperty('--live-gear-left', Math.round(width * gearPosition.x) + 'px');
    settingsButton.style.setProperty('--live-gear-top', Math.round(height * gearPosition.y) + 'px');
  }

  function saveGearPosition() {
    try {
      localStorage.setItem('remoteDeckSettingsPosition', JSON.stringify(gearPosition));
    } catch (error) { /* Keep the location for this session. */ }
  }

  function finishGearDrag(event) {
    if (!gearDrag || gearDrag.id !== event.pointerId) return;
    event.stopPropagation();
    const tap = !nativePointers && !gearDrag.moved && event.type === 'pointerup';
    if (gearDrag.moved) {
      suppressGearClick = nativePointers && event.type === 'pointerup';
      saveGearPosition();
    }
    gearDrag = null;
    settingsButton.classList.remove('is-dragging');
    if (tap) settingsButton.click();
  }

  if (settingsArea) {
    onPointer(settingsButton, 'pointerdown', event => {
      event.stopPropagation();
      if (event.button !== 0 || gearDrag) return;
      cancelGesture();
      suppressGearClick = false;
      const bounds = settingsButton.getBoundingClientRect();
      const start = pointOf(event);
      gearDrag = { id: event.pointerId, start, offsetX: start.x - bounds.left, offsetY: start.y - bounds.top };
      if (nativePointers) settingsButton.setPointerCapture(event.pointerId);
    });
    onPointer(settingsButton, 'pointermove', event => {
      if (!gearDrag || gearDrag.id !== event.pointerId) return;
      event.stopPropagation();
      if (!gearDrag.moved && distance(gearDrag.start, pointOf(event)) < dragThreshold) return;
      gearDrag.moved = true;
      settingsButton.classList.add('is-dragging');
      const area = settingsArea.getBoundingClientRect();
      const width = area.width - settingsButton.offsetWidth;
      const height = area.height - settingsButton.offsetHeight;
      moveGear(width > 0 ? (event.clientX - area.left - gearDrag.offsetX) / width : gearPosition.x,
        height > 0 ? (event.clientY - area.top - gearDrag.offsetY) / height : gearPosition.y);
    });
    for (const type of ['pointerup', 'pointercancel', 'lostpointercapture']) {
      onPointer(settingsButton, type, finishGearDrag);
    }
    settingsButton.addEventListener('keydown', event => {
      const direction = { ArrowLeft: [-1, 0], ArrowRight: [1, 0], ArrowUp: [0, -1], ArrowDown: [0, 1] }[event.key];
      if (!direction) return;
      event.preventDefault();
      moveGear(gearPosition.x + direction[0] * .08, gearPosition.y + direction[1] * .08);
      saveGearPosition();
    });
  }

  function updateViewport() {
    const visual = window.visualViewport;
    viewer.style.setProperty('--live-vw', (visual ? visual.width : window.innerWidth) + 'px');
    viewer.style.setProperty('--live-vh', (visual ? visual.height : window.innerHeight) + 'px');
    viewer.style.setProperty('--live-top', (visual ? visual.offsetTop : 0) + 'px');
    viewer.style.setProperty('--live-left', (visual ? visual.offsetLeft : 0) + 'px');
    positionGear();
    paintSoon();
    scheduleSettings();
  }

  const fullElement = () => document.fullscreenElement || document.webkitFullscreenElement || document.webkitCurrentFullScreenElement;
  const fullscreenRoot = document.documentElement;

  function enableFallbackBack() {
    if (full && !(history.state && history.state[historyKey]))
      history.pushState(Object.assign({}, history.state, { [historyKey]: true }), '');
  }

  function updateFullscreenButton() {
    const label = full ? 'Exit Full Screen' : 'Full Screen';
    fullscreenButton.setAttribute('aria-label', label);
    fullscreenButton.title = label;
    if (!fullscreenButton.firstElementChild) fullscreenButton.textContent = label;
  }

  function enterFullScreen() {
    full = true;
    nativeFull = false;
    cancelGesture();
    viewer.classList.add('is-fullscreen');
    document.body.classList.add('live-fullscreen');
    updateFullscreenButton();
    rotateButton.hidden = find('live-off').hidden = false;
    setSettings(false);
    updateViewport();
    const request = fullscreenRoot.requestFullscreen || fullscreenRoot.webkitRequestFullscreen || fullscreenRoot.webkitRequestFullScreen;
    if (!request) { enableFallbackBack(); return; }
    try {
      const result = request.call(fullscreenRoot);
      if (result && result.catch) result.catch(enableFallbackBack);
      else setTimeout(() => { if (!fullElement()) enableFallbackBack(); }, 300);
    } catch (error) { enableFallbackBack(); }
  }

  function exitBrowserFullscreen() {
    const exit = document.exitFullscreen || document.webkitExitFullscreen || document.webkitCancelFullScreen;
    if (!exit) return;
    try {
      const result = exit.call(document);
      if (result && result.catch) result.catch(() => {});
    } catch (error) { /* The browser may already be exiting. */ }
  }

  function exitFullScreen(fromHistory = false) {
    if (!full) return;
    full = nativeFull = landscape = false;
    cancelGesture();
    viewer.classList.remove('is-fullscreen');
    document.body.classList.remove('live-fullscreen');
    updateFullscreenButton();
    rotateButton.setAttribute('aria-pressed', 'false');
    rotateButton.hidden = find('live-off').hidden = true;
    setSettings(false);
    if (fullElement() === fullscreenRoot) {
      exitBrowserFullscreen();
    }
    if (!fromHistory && history.state && history.state[historyKey]) history.back();
    updateViewport();
  }

  function fullScreenChanged() {
    if (fullElement() === fullscreenRoot) {
      if (!full) {
        exitBrowserFullscreen();
        return;
      }
      nativeFull = true;
    } else if (nativeFull) exitFullScreen();
    updateViewport();
  }

  toggle.addEventListener('click', () => connection ? stop() : start());
  settingsButton.addEventListener('click', event => {
    if (suppressGearClick && (event.detail > 0 || event.pointerType)) {
      suppressGearClick = false;
      return;
    }
    setSettings(toolbar.hidden);
  });
  fullscreenButton.addEventListener('click', () => full ? exitFullScreen() : enterFullScreen());
  rotateButton.addEventListener('click', () => {
    landscape = !landscape;
    rotateButton.setAttribute('aria-pressed', String(landscape));
    cancelGesture();
    updateViewport();
  });
  find('live-off').addEventListener('click', () => stop());
  fitButton.addEventListener('click', () => {
    fill = !fill;
    zoom = 1;
    center.x = center.y = .5;
    updateZoomControls();
    updateViewport();
  });
  resetButton.addEventListener('click', () => {
    fill = false;
    zoom = 1;
    center.x = center.y = .5;
    updateZoomControls();
    updateViewport();
  });
  if (lockButton) lockButton.addEventListener('click', () => {
    cancelGesture();
    setViewLocked(!viewLocked);
  });
  quality.addEventListener('change', () => {
    updatePickerHint(quality);
    updateSettings();
  });
  if (frameRate) {
    updatePickerHint(frameRate);
    frameRate.addEventListener('change', () => {
      updatePickerHint(frameRate);
      try { localStorage.setItem('remoteDeckFrameRate', frameRate.value); } catch (error) { /* Keep using the current setting. */ }
      updateSettings();
    });
  }
  displayPicker.addEventListener('change', () => {
    updatePickerHint(displayPicker);
    cancelGesture();
    releaseDragToggle();
    requestedDisplay = displayPicker.value;
    displaySelection++;
    activeGeneration = 0;
    resetImage();
    showStatus('Switching display…');
    watchStream(connection);
    updateSettings();
  });
  speedButton.addEventListener('click', () => togglePanel(speedPanel, setSpeedPanel));
  speed.addEventListener('input', () => {
    try { localStorage.setItem('remoteDeckTouchSpeed', speed.value); } catch (error) { /* Keep using the current setting. */ }
  });
  controlsButton.addEventListener('click', () => togglePanel(drawer, setDrawer));
  keyboardButton.addEventListener('click', () => togglePanel(keyboard, setKeyboard));
  if (trackpadButton) trackpadButton.addEventListener('click', () => togglePanel(trackpadPanel, setTrackpad));
  find('live-hide-keyboard').addEventListener('click', () => setKeyboard(false));
  keyboard.addEventListener('submit', event => {
    event.preventDefault();
    if (textInput.value && send({ type: 'text', value: textInput.value })) textInput.value = '';
    textInput.focus({ preventScroll: true });
  });
  document.addEventListener('fullscreenchange', fullScreenChanged);
  document.addEventListener('webkitfullscreenchange', fullScreenChanged);
  document.addEventListener('keydown', event => { if (full && event.key === 'Escape') exitFullScreen(); });
  window.addEventListener('popstate', event => { if (full && !(event.state && event.state[historyKey])) exitFullScreen(true); });
  window.addEventListener('resize', updateViewport);
  if (window.visualViewport) window.visualViewport.addEventListener('resize', () => {
    updateViewport();
    if (!full && !keyboard.hidden && document.activeElement === textInput)
      requestAnimationFrame(revealTextInput);
  });
  function orientationChanged() {
    cancelGesture();
    updateViewport();
  }
  if (orientation.addEventListener) orientation.addEventListener('change', orientationChanged);
  else if (orientation.addListener) orientation.addListener(orientationChanged);
  if (window.ResizeObserver) new ResizeObserver(updateViewport).observe(surface);
  document.addEventListener('remotedeck-control-session', event => {
    toggle.disabled = !event.detail;
    if (!event.detail) stop('The remote connection was lost.');
  });
  toggle.disabled = !controlSessionId;
  document.addEventListener('remotedeck-view-changed', () => {
    if (controlsSection.hidden) stop();
  });
  window.addEventListener('pagehide', () => stop());
})();
