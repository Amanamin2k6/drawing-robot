'use strict';

const findButton = document.querySelector('#find');
const previewButton = document.querySelector('#preview');
const shareButton = document.querySelector('#share');
const cameraStatus = document.querySelector('#camera-status');
const shareStatus = document.querySelector('#share-status');
const sharingPanel = document.querySelector('#sharing');
const host = window.chrome.webview;
const media = navigator.mediaDevices;
const views = ['top', 'side'].map(role => ({
  label: `${role[0].toUpperCase()}${role.slice(1)} camera`,
  select: document.querySelector(`#${role}-device`),
  video: document.querySelector(`#${role}-video`),
  stream: null,
  lastFrame: -1,
}));

const canvas = document.createElement('canvas');
const context = canvas.getContext('2d');
let deviceCount = 0;
let busy = false;
let previewsRunning = false;
let shareTimer = null;

function videoReady(view) {
  const track = view.stream?.getVideoTracks()[0];
  return track?.readyState === 'live' && !track.muted && !view.video.paused &&
    view.video.readyState >= HTMLMediaElement.HAVE_CURRENT_DATA && view.video.videoWidth > 0;
}

function setStatus(element, text) {
  if (element.textContent !== text) element.textContent = text;
}

function updateControls() {
  const [top, side] = views.map(view => view.select.value);
  findButton.disabled = busy || previewsRunning;
  previewButton.disabled = busy || (!previewsRunning && ((!top && !side) || (top && top === side)));
  previewButton.textContent = previewsRunning ? 'Stop previews' : 'Start previews';
  shareButton.disabled = shareTimer === null && (!previewsRunning || !views.every(videoReady));
  for (const view of views) {
    view.select.disabled = busy || previewsRunning || deviceCount === 0;
    view.video.toggleAttribute('data-live', videoReady(view));
  }
  if (previewsRunning && !busy) {
    const selected = views.filter(view => view.stream);
    const live = selected.every(videoReady);
    const status = selected.length === 2
      ? (live ? 'Both previews are live. Check framing before moving the robot.' : 'Waiting for both camera feeds…')
      : (live ? `${selected[0].label} preview is live.` : `Waiting for the ${selected[0].label.toLowerCase()} feed…`);
    setStatus(cameraStatus, status);
    if (selected.length === 1) setStatus(shareStatus, 'Sharing is off. Start both previews to share a pair.');
  }
}

function cameraError(error) {
  switch (error.name) {
    case 'NotAllowedError':
    case 'SecurityError':
      return 'Allow desktop apps to access cameras in Windows Settings → Privacy & security → Camera.';
    case 'NotFoundError':
    case 'OverconstrainedError':
      return 'Check the camera connections, then choose Find cameras again.';
    case 'NotReadableError':
    case 'AbortError':
      return 'Close other apps using the cameras and try again. If needed, try a different USB port.';
    default:
      return error.message || 'Try finding the cameras again.';
  }
}

function stopTracks(stream) {
  for (const track of stream?.getTracks() ?? []) track.stop();
}

function assignDevices(devices) {
  deviceCount = devices.length;
  const labels = devices.map(device => device.label || 'Camera');
  for (const { select } of views) {
    const previous = select.value;
    select.replaceChildren(new Option('Choose a camera', ''));
    devices.forEach((device, index) => {
      const label = labels[index];
      const duplicate = labels.indexOf(label) !== labels.lastIndexOf(label);
      select.add(new Option(duplicate ? `${label} (${index + 1})` : label, device.deviceId));
    });
    if (devices.some(device => device.deviceId === previous)) select.value = previous;
  }
}

function findCameras() {
  busy = true;
  updateControls();
  setStatus(cameraStatus, 'Finding cameras…');
  host.postMessage({ action: 'find' });
}

async function listCameras() {
  try {
    const inputs = (await media.enumerateDevices()).filter(device => device.kind === 'videoinput');
    const devices = inputs.filter(device => device.deviceId);
    assignDevices(devices);
    if (devices.length === 0 && inputs.length > 0) {
      setStatus(cameraStatus, 'Allow desktop apps to access cameras in Windows Settings → Privacy & security → Camera.');
    } else {
      showSelectionStatus();
    }
  } catch (error) {
    assignDevices([]);
    setStatus(cameraStatus, cameraError(error));
  } finally {
    busy = false;
    updateControls();
  }
}

function showSelectionStatus() {
  const [top, side] = views.map(view => view.select.value);
  let text = 'Choose a camera for either view, or assign one to each view.';
  if (deviceCount === 0) text = 'No camera found. Connect a camera and choose Find cameras again.';
  else if (top && top === side) text = 'Choose a different device for each view.';
  else if (top && side) text = 'Start previews and verify each camera is assigned to the right view.';
  else if (top || side) text = 'Start your selected preview, or assign a second camera.';
  else if (deviceCount === 1) text = 'One camera found. Choose the view you want to preview.';
  setStatus(cameraStatus, text);
}

async function startPreviews() {
  busy = true;
  updateControls();
  let failedView;
  const selected = views.filter(view => view.select.value);
  try {
    for (const view of selected) {
      failedView = view;
      setStatus(cameraStatus, `Starting the ${view.label.toLowerCase()}…`);
      view.stream = await media.getUserMedia({
        audio: false,
        video: { deviceId: { exact: view.select.value }, width: { ideal: 960 }, height: { ideal: 720 }, frameRate: { ideal: 15 } },
      });
    }
    for (const view of selected) {
      failedView = view;
      const [track] = view.stream.getVideoTracks();
      if (track.readyState !== 'live') throw new DOMException('The camera disconnected.', 'NotFoundError');
      track.addEventListener('ended', () => stopPreviews(`${view.label} disconnected. Find cameras to reconnect.`));
      track.addEventListener('mute', updateControls);
      track.addEventListener('unmute', updateControls);
      view.video.srcObject = view.stream;
    }
    previewsRunning = true;
    for (const view of selected) {
      const stream = view.stream;
      view.video.play().catch(() => {
        if (view.stream === stream) stopPreviews(`${view.label} preview could not play. Try starting previews again.`);
      });
    }
  } catch (error) {
    stopPreviews(`${failedView.label} could not start. ${cameraError(error)}`);
  } finally {
    busy = false;
    updateControls();
  }
}

function stopPreviews(message) {
  previewsRunning = false;
  stopSharing();
  for (const view of views) {
    stopTracks(view.stream);
    view.stream = null;
    view.video.srcObject = null;
  }
  setStatus(cameraStatus, message);
  updateControls();
}

function publishFrame() {
  if (!views.every(videoReady)) {
    host.postMessage({ action: 'clear' });
    setStatus(shareStatus, 'Waiting for both camera feeds…');
    return;
  }
  if (views.some(view => view.lastFrame === view.video.currentTime)) return;

  const panelWidth = 960;
  const panelHeight = 720;
  const labelHeight = 40;
  canvas.width = panelWidth * 2;
  canvas.height = panelHeight + labelHeight;
  context.fillStyle = '#172629';
  context.fillRect(0, 0, canvas.width, canvas.height);
  context.fillStyle = '#ffffff';
  context.font = 'bold 22px sans-serif';
  views.forEach((view, index) => {
    const { video } = view;
    const offset = panelWidth * index;
    const scale = Math.min(panelWidth / video.videoWidth, panelHeight / video.videoHeight);
    const width = video.videoWidth * scale;
    const height = video.videoHeight * scale;
    context.fillText(view.label, offset + 16, 28);
    context.drawImage(video, offset + (panelWidth - width) / 2, labelHeight + (panelHeight - height) / 2, width, height);
    view.lastFrame = video.currentTime;
  });
  host.postMessage({ action: 'publish', jpeg: canvas.toDataURL('image/jpeg', 0.85).split(',')[1] });
}

function startSharing() {
  for (const view of views) view.lastFrame = -1;
  shareTimer = setInterval(publishFrame, 125);
  sharingPanel.setAttribute('data-sharing', '');
  shareButton.textContent = 'Stop sharing';
  setStatus(shareStatus, 'Preparing the first camera pair…');
  publishFrame();
  updateControls();
}

function stopSharing() {
  clearInterval(shareTimer);
  shareTimer = null;
  canvas.width = 0;
  host.postMessage({ action: 'clear' });
  sharingPanel.removeAttribute('data-sharing');
  shareButton.textContent = 'Share locally';
  setStatus(shareStatus, 'Sharing is off. Previews are visible in this window.');
  updateControls();
}

findButton.addEventListener('click', findCameras);
previewButton.addEventListener('click', () => {
  if (previewsRunning) stopPreviews('Previews stopped. Start them again when ready.');
  else startPreviews();
});
shareButton.addEventListener('click', () => {
  if (shareTimer === null) startSharing();
  else stopSharing();
});
host.addEventListener('message', event => {
  if (event.data === 'camera-access-ready') listCameras();
  if (event.data === 'camera-access-unavailable') {
    busy = false;
    setStatus(cameraStatus, 'Camera access could not be initialized. Close and reopen the camera window.');
    updateControls();
  }
  if (shareTimer !== null && event.data === 'published') {
    setStatus(shareStatus, 'Both views are available to local capture tools.');
  }
});
for (const { select, video } of views) {
  select.addEventListener('change', () => { showSelectionStatus(); updateControls(); });
  video.addEventListener('playing', updateControls);
}
