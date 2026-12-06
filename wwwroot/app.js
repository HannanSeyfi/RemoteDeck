const pairingSection=document.querySelector('#pairing'),controlsSection=document.querySelector('#controls'),connectionLabel=document.querySelector('#connection'),pairForm=document.querySelector('#pair-form'),pairError=document.querySelector('#pair-error'),touchpad=document.querySelector('#touchpad'),sensitivityInput=document.querySelector('#sensitivity'),dragButton=document.querySelector('#drag-button');let socket=null,reconnectTimer=null,dragEnabled=false,pendingDx=0,pendingDy=0,movementFrame=null,touchMode=null,lastX=0,lastY=0,totalMovement=0,touchStartedAt=0;
let hasPairing=false,controlConnected=false,filesConnected=false;
function renderConnection(){const onFiles=!document.querySelector('#files').hidden,connected=onFiles?filesConnected:controlConnected;connectionLabel.textContent=connected?'Connected':'Disconnected';connectionLabel.classList.toggle('connected',connected)}
document.addEventListener('remotedeck-files-status',event=>{filesConnected=event.detail.connected;renderConnection()});
document.addEventListener('remotedeck-view-changed',renderConnection);
document.addEventListener('remotedeck-unpaired',()=>{hasPairing=false;clearTimeout(reconnectTimer);socket?.close();showPaired({paired:false});renderConnection()});
function showPaired(status){hasPairing=!!status.paired;pairingSection.hidden=false;document.querySelector('#paired-content').hidden=true;if(status.paired){pairingSection.hidden=true;document.querySelector('#paired-content').hidden=false;document.querySelector('#computer-name').textContent=status.computerName||'your laptop';document.dispatchEvent(new CustomEvent('remotedeck-paired'));connect()}}
async function initialize(){const r=await fetch('/api/status',{cache:'no-store'});if(!r.ok)throw new Error('Cannot reach PC');showPaired(await r.json())}
pairForm.addEventListener('submit',async e=>{e.preventDefault();pairError.textContent='';const button=pairForm.querySelector('button');button.disabled=true;try{const r=await fetch('/api/pair',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({code:document.querySelector('#pair-code').value,deviceName:document.querySelector('#device-name').value})});if(!r.ok){pairError.textContent='Pairing failed. Check the code and try again.';return}await initialize()}catch{pairError.textContent='Cannot reach the laptop. Check your Wi-Fi and try again.'}finally{button.disabled=false}});
let controlSessionId = null;
function controlSessionChanged(id) {
  controlSessionId = id;
  document.dispatchEvent(new CustomEvent('remotedeck-control-session', { detail: id }));
}

function connect() {
  clearTimeout(reconnectTimer);
  if (!hasPairing) return;
  const protocol = location.protocol === 'https:' ? 'wss:' : 'ws:';
  const connection = new WebSocket(`${protocol}//${location.host}/ws`);
  socket = connection;
  connection.addEventListener('open', () => { controlConnected = true; renderConnection(); });
  connection.addEventListener('message', event => {
    const message = JSON.parse(event.data);
    if (socket === connection && message.type === 'session') controlSessionChanged(message.id);
  });
  connection.addEventListener('close', () => {
    if (connection !== socket) return;
    controlConnected = false;
    controlSessionChanged(null);
    renderConnection();
    dragEnabled = false;
    dragButton.textContent = 'Drag off';
    if (hasPairing) reconnectTimer = setTimeout(connect, 1500);
  });
  connection.addEventListener('error', () => connection.close());
}

function send(message) {
  if (socket?.readyState !== WebSocket.OPEN) return false;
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
touchpad.addEventListener('touchstart',e=>{e.preventDefault();touchStartedAt=performance.now();totalMovement=0;if(e.touches.length===1){touchMode='move';lastX=e.touches[0].clientX;lastY=e.touches[0].clientY}else if(e.touches.length===2){touchMode='scroll';lastY=(e.touches[0].clientY+e.touches[1].clientY)/2}},{passive:false});touchpad.addEventListener('touchmove',e=>{e.preventDefault();if(e.touches.length===1&&touchMode==='move'){const x=e.touches[0].clientX,y=e.touches[0].clientY,dx=x-lastX,dy=y-lastY;totalMovement+=Math.abs(dx)+Math.abs(dy);lastX=x;lastY=y;queueMovement(dx,dy)}else if(e.touches.length===2){const y=(e.touches[0].clientY+e.touches[1].clientY)/2,dy=y-lastY;totalMovement+=Math.abs(dy);lastY=y;send({type:'scroll',delta:Math.round(-dy*8)})}},{passive:false});touchpad.addEventListener('touchend',e=>{e.preventDefault();if(e.touches.length)return;const d=performance.now()-touchStartedAt;if(touchMode==='move'&&totalMovement<8&&d<300)send({type:'click',button:'left'});if(touchMode==='scroll'&&totalMovement<8&&d<350)send({type:'click',button:'right'});touchMode=null},{passive:false});
document.querySelectorAll('[data-click]').forEach(b=>b.addEventListener('click',()=>send({type:'click',button:b.dataset.click})));document.querySelectorAll('[data-key]').forEach(b=>b.addEventListener('click',()=>send({type:'key',key:b.dataset.key})));document.querySelectorAll('[data-media]').forEach(b=>b.addEventListener('click',()=>send({type:'media',action:b.dataset.media})));dragButton.addEventListener('click',()=>{dragEnabled=!dragEnabled;send({type:'button',button:'left',state:dragEnabled?'down':'up'});dragButton.textContent=dragEnabled?'Drag on':'Drag off'});document.querySelector('#send-text').addEventListener('click',()=>{const i=document.querySelector('#text-input');if(i.value)send({type:'text',value:i.value});i.value=''});window.addEventListener('pagehide',()=>{if(dragEnabled)send({type:'button',button:'left',state:'up'})});initialize().catch(()=>connectionLabel.textContent='Cannot reach PC');
