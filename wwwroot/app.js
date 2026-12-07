const pairingSection=document.querySelector('#pairing'),controlsSection=document.querySelector('#controls'),connectionLabel=document.querySelector('#connection'),pairForm=document.querySelector('#pair-form'),pairError=document.querySelector('#pair-error'),touchpad=document.querySelector('#touchpad'),sensitivityInput=document.querySelector('#sensitivity'),dragButton=document.querySelector('#drag-button');let socket=null,reconnectTimer=null,dragEnabled=false,pendingDx=0,pendingDy=0,movementFrame=null,touchMode=null,lastX=0,lastY=0,totalMovement=0,touchStartedAt=0;
let hasPairing=false,controlConnected=false,filesConnected=false,connecting=false,controlStatus='Connecting';
const controlNote = document.querySelector('#control-connection-note');
const controlMessage = document.querySelector('#control-connection-message');
const takeControlButton = document.querySelector('#take-control');
function renderConnection(){const onFiles=!document.querySelector('#files').hidden,connected=onFiles?filesConnected:controlConnected;connectionLabel.textContent=onFiles?(connected?'Connected':'Disconnected'):controlStatus;connectionLabel.classList.toggle('connected',connected)}

function showControlStatus(status, detail = '') {
  controlStatus = status;
  if (controlNote) {
    controlNote.hidden = !detail;
    controlMessage.textContent = detail;
    takeControlButton.hidden = status !== 'In use';
  }
  renderConnection();
}
document.addEventListener('remotedeck-files-status',event=>{filesConnected=event.detail.connected;renderConnection()});
document.addEventListener('remotedeck-view-changed',renderConnection);
document.addEventListener('remotedeck-unpaired',()=>{hasPairing=false;clearTimeout(reconnectTimer);if(socket)socket.close();showPaired({paired:false});showControlStatus('Disconnected')});
function showPaired(status){hasPairing=!!status.paired;pairingSection.hidden=false;document.querySelector('#paired-content').hidden=true;if(status.paired){pairingSection.hidden=true;document.querySelector('#paired-content').hidden=false;document.querySelector('#computer-name').textContent=status.computerName||'your laptop';document.dispatchEvent(new CustomEvent('remotedeck-paired'));connect()}}
async function initialize(){const r=await fetch('/api/status',{cache:'no-store',credentials:'same-origin'});if(!r.ok)throw new Error('Cannot reach PC');showPaired(await r.json())}
pairForm.addEventListener('submit',async e=>{e.preventDefault();pairError.textContent='';const button=pairForm.querySelector('button');button.disabled=true;try{const r=await fetch('/api/pair',{method:'POST',credentials:'same-origin',headers:{'Content-Type':'application/json'},body:JSON.stringify({code:document.querySelector('#pair-code').value,deviceName:document.querySelector('#device-name').value})});if(!r.ok){pairError.textContent='Pairing failed. Check the code and try again.';return}await initialize()}catch(error){pairError.textContent='Cannot reach the laptop. Check your Wi-Fi and try again.'}finally{button.disabled=false}});
let controlSessionId = null;
function controlSessionChanged(id) {
  controlSessionId = id;
  document.dispatchEvent(new CustomEvent('remotedeck-control-session', { detail: id }));
}

async function requestSocketProtocol(session, takeControl = false) {
  const response = await fetch('/api/socket-ticket', {
    method: 'POST', cache: 'no-store', credentials: 'same-origin',
    headers: { 'Content-Type': 'application/json', 'X-RemoteDeck-Request': '1' },
    body: JSON.stringify({ session, takeControl })
  });
  if (response.status === 404) return null;
  if (!response.ok) {
    const error = new Error('Could not prepare the connection');
    error.status = response.status;
    throw error;
  }
  return (await response.json()).protocol;
}

function openRemoteSocket(path, ticket) {
  const protocol = location.protocol === 'https:' ? 'wss:' : 'ws:';
  const url = `${protocol}//${location.host}${path}`;
  return ticket ? new WebSocket(url, ticket) : new WebSocket(url);
}

function retryControl() {
  if (hasPairing) reconnectTimer = setTimeout(connect, 1500);
}

async function connect(takeControl = false) {
  clearTimeout(reconnectTimer);
  if (!hasPairing || connecting || (socket && socket.readyState < WebSocket.CLOSING)) return;
  connecting = true;
  if (takeControlButton) takeControlButton.disabled = true;
  let connection;
  try {
    const ticket = await requestSocketProtocol(null, takeControl);
    if (!hasPairing) return;
    connection = openRemoteSocket('/ws', ticket);
  } catch (error) {
    if (!hasPairing) return;
    if (error.status === 401) {
      document.dispatchEvent(new CustomEvent('remotedeck-unpaired'));
      pairError.textContent = 'Pair this device again to connect.';
      return;
    }
    if (error.status === 409) showControlStatus('In use', 'Another Remote Deck tab has control of the laptop.');
    else if (error.status === 503) showControlStatus('Disabled', 'Remote control is disabled on the laptop.');
    else showControlStatus('Disconnected', 'Could not open the control connection. Retrying…');
    retryControl();
    return;
  } finally {
    connecting = false;
    if (takeControlButton) takeControlButton.disabled = false;
  }
  socket = connection;
  connection.addEventListener('open', () => { controlConnected = true; showControlStatus('Connected'); });
  connection.addEventListener('message', event => {
    const message = JSON.parse(event.data);
    if (socket === connection && message.type === 'session') controlSessionChanged(message.id);
  });
  connection.addEventListener('close', () => {
    if (connection !== socket) return;
    socket = null;
    controlConnected = false;
    controlSessionChanged(null);
    showControlStatus('Disconnected');
    dragEnabled = false;
    dragButton.textContent = 'Drag off';
    retryControl();
  });
  connection.addEventListener('error', () => connection.close());
}

if (takeControlButton) takeControlButton.addEventListener('click', () => connect(true));

function send(message) {
  if (!socket || socket.readyState !== WebSocket.OPEN) return false;
  socket.send(JSON.stringify(message));
  return true;
}
function releaseDragToggle() {
  if (!dragEnabled) return;
  send({ type: 'button', button: 'left', state: 'up' });
  dragEnabled = false;
  dragButton.textContent = 'Drag off';
}
function queueMovement(dx,dy){pendingDx+=dx;pendingDy+=dy;if(movementFrame!==null)return;movementFrame=requestAnimationFrame(()=>{const s=Number(sensitivityInput.value),x=Math.round(pendingDx*s),y=Math.round(pendingDy*s);pendingDx=0;pendingDy=0;movementFrame=null;if(x||y)send({type:'move',dx:x,dy:y})})}
function resetTrackpadGesture() {
  if (movementFrame !== null) cancelAnimationFrame(movementFrame);
  movementFrame = null;
  pendingDx = pendingDy = 0;
  touchMode = null;
}

touchpad.addEventListener('touchstart', event => {
  event.preventDefault();
  touchStartedAt = performance.now();
  totalMovement = 0;
  if (event.touches.length === 1) {
    touchMode = 'move';
    lastX = event.touches[0].clientX;
    lastY = event.touches[0].clientY;
  } else if (event.touches.length === 2) {
    touchMode = 'scroll';
    lastY = (event.touches[0].clientY + event.touches[1].clientY) / 2;
  } else {
    resetTrackpadGesture();
  }
}, { passive: false });
touchpad.addEventListener('touchmove', event => {
  event.preventDefault();
  if (event.touches.length === 1 && touchMode === 'move') {
    const { clientX, clientY } = event.touches[0];
    const dx = clientX - lastX, dy = clientY - lastY;
    totalMovement += Math.abs(dx) + Math.abs(dy);
    lastX = clientX;
    lastY = clientY;
    queueMovement(dx, dy);
  } else if (event.touches.length === 2 && touchMode === 'scroll') {
    const y = (event.touches[0].clientY + event.touches[1].clientY) / 2;
    const dy = y - lastY;
    totalMovement += Math.abs(dy);
    lastY = y;
    send({ type: 'scroll', delta: Math.round(-dy * 8) });
  }
}, { passive: false });
touchpad.addEventListener('touchend', event => {
  event.preventDefault();
  if (event.touches.length) return;
  const duration = performance.now() - touchStartedAt;
  if (touchMode === 'move' && totalMovement < 8 && duration < 300) send({ type: 'click', button: 'left' });
  if (touchMode === 'scroll' && totalMovement < 8 && duration < 350) send({ type: 'click', button: 'right' });
  touchMode = null;
}, { passive: false });
touchpad.addEventListener('touchcancel', resetTrackpadGesture);
document.querySelectorAll('[data-click]').forEach(b=>b.addEventListener('click',()=>send({type:'click',button:b.dataset.click})));document.querySelectorAll('[data-key]').forEach(b=>b.addEventListener('click',()=>send({type:'key',key:b.dataset.key})));document.querySelectorAll('[data-media]').forEach(b=>b.addEventListener('click',()=>send({type:'media',action:b.dataset.media})));dragButton.addEventListener('click',()=>{dragEnabled=!dragEnabled;send({type:'button',button:'left',state:dragEnabled?'down':'up'});dragButton.textContent=dragEnabled?'Drag on':'Drag off'});document.querySelector('#send-text').addEventListener('click',()=>{const i=document.querySelector('#text-input');if(i.value)send({type:'text',value:i.value});i.value=''});window.addEventListener('pagehide',()=>{if(dragEnabled)send({type:'button',button:'left',state:'up'})});initialize().catch(()=>connectionLabel.textContent='Cannot reach PC');
