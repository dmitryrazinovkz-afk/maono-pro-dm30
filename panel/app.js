"use strict";

(() => {
  const defaults = Object.freeze({schema_version: 1, mode: 7, color_a: "#0088FF", color_b: "#7B2CFF", effect: "wave", speed: 1, brightness: 100});
  const modeNames = ["Красный", "Оранжевый", "Жёлтый", "Зелёный", "Голубой", "Синий", "Фиолетовый", "Радуга", "Пользовательский"];
  const effectNames = {split: "Пополам", gradient: "Градиент", wave: "Волна"};
  const $ = id => document.getElementById(id);
  const presetButtons = [...document.querySelectorAll("[data-mode]")];
  const effectButtons = [...document.querySelectorAll("[data-effect]")];
  const sectors = [], frameSwatches = [];
  let profile = {...defaults}, savedProfile = null, token = "", revision = 0;
  let playing = !window.matchMedia("(prefers-reduced-motion: reduce)").matches;
  let previewBusy = false, previewQueued = false, previewController = null, debounceTimer = null;
  let saveBusy = false, connected = false, pollTimer = null, lastFrame = null, failures = 0;
  let statusTimer = null, operation = 0;
  let simulation = true, live = null, deviceBusy = false, devicePollTimer = null, devicePollBusy = false;
  let metadataRequest = 0, metadataApplied = 0;

  const clone = value => JSON.parse(JSON.stringify(value));
  const sameProfile = (a, b) => a !== null && b !== null && Object.keys(defaults).every(key => a[key] === b[key]);
  const animated = () => profile.mode === 7 || (profile.mode === 8 && profile.effect === "wave");
  const hexValid = value => /^#[0-9A-F]{6}$/i.test(value);
  const speedLabel = value => `${Number(value.toFixed(2)).toLocaleString("ru-RU")}×`;
  const validHexFields = () => profile.mode !== 8 || [$("color-a-hex"), $("color-b-hex")].every(input => hexValid(input.value));

  function normalize(next) {
    const result = {...defaults};
    if (!next || typeof next !== "object") return result;
    if (Number.isInteger(next.mode) && next.mode >= 0 && next.mode <= 8) result.mode = next.mode;
    for (const key of ["color_a", "color_b"]) if (typeof next[key] === "string" && hexValid(next[key])) result[key] = next[key].toUpperCase();
    if (Object.hasOwn(effectNames, next.effect)) result.effect = next.effect;
    if (Number.isFinite(next.speed)) result.speed = Math.max(0.25, Math.min(3, next.speed));
    if (Number.isFinite(next.brightness)) result.brightness = Math.round(Math.max(0, Math.min(100, next.brightness)));
    return result;
  }

  function createPreview() {
    const ns = "http://www.w3.org/2000/svg";
    const point = (radius, angle) => [140 + radius * Math.cos(angle * Math.PI / 180), 140 + radius * Math.sin(angle * Math.PI / 180)];
    for (let i = 0; i < 6; i++) {
      const angle = -90 + i * 60, start = angle - 26, end = angle + 26;
      const points = [point(96, start), point(96, end), point(77, end), point(77, start)];
      const path = document.createElementNS(ns, "path");
      path.setAttribute("d", `M${points[0]} A96 96 0 0 1 ${points[1]} L${points[2]} A77 77 0 0 0 ${points[3]} Z`);
      path.setAttribute("class", "led-sector");
      path.setAttribute("fill", "#30343e");
      path.dataset.led = String(i + 1);
      $("led-sectors").append(path); sectors.push(path);
      const number = document.createElementNS(ns, "text"), xy = point(114, angle);
      number.setAttribute("x", String(xy[0])); number.setAttribute("y", String(xy[1])); number.setAttribute("class", "led-number"); number.textContent = String(i + 1); $("led-numbers").append(number);
      const swatch = document.createElement("div"); swatch.className = "frame-swatch"; swatch.setAttribute("role", "listitem");
      const color = document.createElement("span"); color.className = "frame-swatch-color";
      const label = document.createElement("span"); label.className = "frame-swatch-number"; label.textContent = String(i + 1);
      swatch.append(color, label); $("frame-swatches").append(swatch); frameSwatches.push({swatch, color});
    }
  }

  function drawFrame(frame) {
    if (!frame || !Array.isArray(frame.rgb) || frame.rgb.length !== 6 || frame.rgb.some(rgb => !Array.isArray(rgb) || rgb.length !== 3 || rgb.some(value => !Number.isFinite(value) || value < 0 || value > 255))) return;
    lastFrame = frame;
    frame.rgb.forEach((rgb, i) => {
      const values = rgb.map(Math.round), css = `rgb(${values.join(", ")})`, hex = "#" + values.map(value => value.toString(16).padStart(2, "0")).join("").toUpperCase();
      sectors[i].setAttribute("fill", css); sectors[i].dataset.rgb = values.join(",");
      frameSwatches[i].color.style.backgroundColor = css;
      frameSwatches[i].swatch.title = `LED ${i + 1}: ${hex}`;
      frameSwatches[i].swatch.setAttribute("aria-label", `Светодиод ${i + 1}: ${hex}`);
    });
    $("ring-preview").setAttribute("aria-label", `Условная схема кольца: ${modeNames[profile.mode]}, яркость ${profile.brightness} процентов, шесть светодиодов`);
  }

  function status(text, kind = "") {
    clearTimeout(statusTimer); $("save-status").textContent = text; $("save-status").className = `save-status${kind ? ` is-${kind}` : ""}`;
  }

  function updateDirtyStatus() {
    if (saveBusy) return;
    if (!connected) status("Локальная панель недоступна", "error");
    else if (!validHexFields()) status("Введите цвет в формате #RRGGBB", "error");
    else if (!sameProfile(profile, savedProfile)) status("Изменения не сохранены", "dirty");
    else status("Профиль сохранён на этом ПК");
  }

  function updateButtons() {
    $("save-button").disabled = saveBusy || !token || !validHexFields();
    $("reset-button").disabled = saveBusy || !token;
    const canAnimate = animated();
    $("pause-button").disabled = !canAnimate;
    $("pause-button").setAttribute("aria-pressed", String(!playing && canAnimate));
    $("pause-button").setAttribute("aria-label", simulation ? (playing ? "Приостановить анимацию" : "Продолжить анимацию") : (playing ? "Приостановить анимацию схемы" : "Продолжить анимацию схемы"));
    $("pause-button").title = simulation ? "" : "Меняет только предпросмотр; эффект на микрофоне продолжает работать";
    $("pause-label").textContent = playing ? (simulation ? "Пауза" : "Пауза схемы") : "Продолжить";
    $("pause-icon").firstElementChild.setAttribute("d", playing ? "M5 3v10M11 3v10" : "M5 3l8 5-8 5Z");
    const active = live && ["connecting", "connected", "stopping"].includes(live.state);
    $("device-button").textContent = deviceBusy ? "Подождите…" : (active ? "Остановить подсветку" : "Включить подсветку");
    $("device-button").disabled = deviceBusy || saveBusy || !token || live?.state === "stopping" || (!active && !validHexFields());
  }

  function updateDeviceMetadata(data, requestNumber) {
    if (requestNumber < metadataApplied) return;
    metadataApplied = requestNumber;
    simulation = data.simulation;
    live = simulation ? null : data.live;
    const labels = {connecting: "Подключаем DM30…", connected: "DM30 подключён • подсветка активна", stopping: "Останавливаем подсветку…", stopped: "Управление остановлено", error: "Управление подсветкой прервано"};
    $("device-status-text").textContent = simulation ? "Симуляция • микрофон не изменяется" : labels[live.state];
    $("device-status").dataset.state = simulation ? "simulation" : live.state;
    $("device-controls").hidden = simulation;
    $("brightness-label").textContent = simulation ? "Яркость" : "Яркость профиля";
    $("brightness-note").hidden = simulation;
    $("connection-caption").textContent = simulation ? "Без подключения к микрофону" : (live.state === "connected" ? "Управление DM30 по USB" : "Локальное управление DM30");
    $("device-error").textContent = !simulation && typeof live.error === "string" ? live.error : "";
    $("device-error").hidden = !$("device-error").textContent;
    updateButtons();
  }

  function syncForm() {
    const custom = profile.mode === 8;
    $("custom-settings").hidden = !custom;
    $("custom-mode").setAttribute("aria-expanded", String(custom));
    $("mode-name").textContent = modeNames[profile.mode];
    presetButtons.forEach(button => button.setAttribute("aria-pressed", String(Number(button.dataset.mode) === profile.mode)));
    effectButtons.forEach(button => button.setAttribute("aria-pressed", String(button.dataset.effect === profile.effect)));
    for (const [letter, key] of [["a", "color_a"], ["b", "color_b"]]) {
      $(`color-${letter}`).value = profile[key];
      const hex = $(`color-${letter}-hex`);
      if (document.activeElement !== hex) {hex.value = profile[key]; hex.removeAttribute("aria-invalid");}
    }
    $("brightness").value = String(profile.brightness); $("brightness-value").value = `${profile.brightness}%`;
    $("brightness").style.setProperty("--range-progress", `${profile.brightness}%`);
    $("speed").value = String(profile.speed); $("speed-value").value = speedLabel(profile.speed);
    $("speed").style.setProperty("--range-progress", `${(profile.speed - 0.25) / 2.75 * 100}%`);
    $("speed").disabled = profile.effect !== "wave"; $("speed-control").classList.toggle("is-disabled", profile.effect !== "wave");
    $("effect-description").textContent = profile.mode === 8 ? `${effectNames[profile.effect]}${profile.effect === "wave" ? ` · ${speedLabel(profile.speed)}` : ""}` : modeNames[profile.mode];
    updateButtons();
  }

  function setConnectionError(message) {
    $("connection-error-text").textContent = message; $("connection-error").hidden = false;
  }

  function updateWarning(value) {
    $("profile-warning").textContent = typeof value === "string" ? value : "";
    $("profile-warning").hidden = !$("profile-warning").textContent;
  }

  async function api(path, body, signal) {
    const requestNumber = ++metadataRequest;
    const options = {method: body === undefined ? "GET" : "POST", credentials: "same-origin", cache: "no-store", signal, headers: {"Accept": "application/json"}};
    if (body !== undefined) {options.headers["Content-Type"] = "application/json"; options.headers["X-DM30-Token"] = token; options.body = JSON.stringify(body);}
    const response = await fetch(path, options);
    const data = await response.json();
    if (!response.ok) throw new Error(typeof data.error === "string" ? data.error : "Локальная панель отклонила запрос.");
    const liveStates = ["connecting", "connected", "stopping", "stopped", "error"];
    if (typeof data.simulation !== "boolean" || (data.simulation === false && (!data.live || !liveStates.includes(data.live.state)))) throw new Error("Сервер не подтвердил режим управления подсветкой.");
    updateDeviceMetadata(data, requestNumber);
    return data;
  }

  async function toggleDevice() {
    if (simulation || deviceBusy || !token) return;
    const active = ["connecting", "connected", "stopping"].includes(live.state);
    deviceBusy = true; updateButtons();
    try {
      // The server starts from the latest draft, without writing a saved file.
      if (!active) await api("/api/preview", clone(profile));
      await api(active ? "/api/device/stop" : "/api/device/start", {});
    } catch (error) {
      $("device-error").textContent = error.message;
      $("device-error").hidden = false;
    } finally {deviceBusy = false; updateButtons();}
  }

  async function pollDevice() {
    clearTimeout(devicePollTimer);
    if (!simulation && token && !document.hidden && !devicePollBusy) {
      devicePollBusy = true;
      try {
        // Status refresh never replaces the form or its unsaved values.
        await api("/api/state");
      } catch (error) {
        $("device-status-text").textContent = "Локальная панель недоступна";
        $("device-status").dataset.state = "error";
      } finally {devicePollBusy = false;}
    }
    devicePollTimer = setTimeout(pollDevice, 1000);
  }

  async function requestPreview() {
    if (!token) {previewQueued = true; return;}
    if (previewBusy) {previewQueued = true; return;}
    previewBusy = true; previewQueued = false;
    const wantedRevision = revision, wantedOperation = operation, wanted = clone(profile);
    const controller = new AbortController(); previewController = controller;
    try {
      const result = await api("/api/preview", wanted, controller.signal);
      if (wantedRevision === revision && wantedOperation === operation) {
        const recovered = !connected;
        drawFrame(result.frame); failures = 0; connected = true; $("connection-error").hidden = true;
        if (recovered) updateDirtyStatus();
      }
    } catch (error) {
      if (error.name !== "AbortError") {
        failures++; connected = false;
        setConnectionError("Не удалось получить предпросмотр. Проверьте, что локальная панель запущена.");
        updateDirtyStatus();
      }
    } finally {
      previewBusy = false;
      if (previewController === controller) previewController = null;
      if (previewQueued && !saveBusy && !document.hidden) {previewQueued = false; queueMicrotask(requestPreview);}
    }
  }

  function edit(patch, immediate = false) {
    profile = {...profile, ...patch}; revision++; syncForm(); updateDirtyStatus();
    clearTimeout(debounceTimer);
    if (immediate) requestPreview(); else debounceTimer = setTimeout(requestPreview, 100);
  }

  async function loadState() {
    $("retry-button").disabled = true;
    const before = revision;
    try {
      const result = await api("/api/state");
      if (typeof result.token !== "string" || !result.token) throw new Error("Отсутствует токен локальной панели.");
      token = result.token;
      const loadedProfile = normalize(result.profile);
      savedProfile = result.saved === true ? clone(loadedProfile) : null;
      if (before === revision && revision === 0) {profile = clone(loadedProfile); drawFrame(result.frame);}
      updateWarning(result.warning);
      connected = true; failures = 0; $("connection-error").hidden = true;
      syncForm(); updateDirtyStatus(); requestPreview();
    } catch (error) {
      connected = false; setConnectionError("Не удалось подключиться к локальной панели. Запустите её и повторите попытку."); updateDirtyStatus();
    } finally {$("retry-button").disabled = false; updateButtons();}
  }

  async function save() {
    if (saveBusy || !token || !validHexFields()) return;
    saveBusy = true; updateButtons(); status("Сохраняем профиль…");
    const before = revision, snapshot = clone(profile);
    try {
      const result = await api("/api/profile", snapshot);
      if (result.saved !== true) throw new Error("Сервер не подтвердил сохранение профиля.");
      savedProfile = normalize(result.profile || snapshot); connected = true; $("connection-error").hidden = true;
      updateWarning(result.warning);
      if (before === revision) {status("Профиль сохранён на этом ПК", "saved"); statusTimer = setTimeout(updateDirtyStatus, 2600);}
      else status("Профиль сохранён. Есть новые изменения", "dirty");
    } catch (error) {status("Не удалось сохранить профиль. Попробуйте ещё раз", "error");}
    finally {saveBusy = false; updateButtons(); if (previewQueued) requestPreview();}
  }

  async function reset() {
    if (saveBusy || !token) return;
    saveBusy = true; operation++; revision++; previewQueued = false; previewController?.abort(); clearTimeout(debounceTimer);
    updateButtons(); status("Сбрасываем настройки…");
    const resetRevision = revision;
    try {
      const result = await api("/api/reset", {});
      if (result.saved !== true) throw new Error("Сервер не подтвердил сохранение настроек.");
      savedProfile = normalize(result.profile || defaults);
      updateWarning(result.warning);
      if (revision === resetRevision) {profile = clone(savedProfile); syncForm(); drawFrame(result.frame); status("Настройки сброшены", "saved"); statusTimer = setTimeout(updateDirtyStatus, 2600);}
      else status("Настройки сброшены. Есть новые изменения", "dirty");
      connected = true; $("connection-error").hidden = true;
    } catch (error) {status("Не удалось сбросить настройки. Попробуйте ещё раз", "error");}
    finally {saveBusy = false; updateButtons(); requestPreview();}
  }

  function poll() {
    clearTimeout(pollTimer);
    if (token && playing && animated() && !document.hidden && !saveBusy) requestPreview();
    pollTimer = setTimeout(poll, failures ? Math.min(5000, 500 * failures) : 100);
  }

  presetButtons.forEach(button => button.addEventListener("click", () => edit({mode: Number(button.dataset.mode)}, true)));
  effectButtons.forEach(button => button.addEventListener("click", () => edit({effect: button.dataset.effect}, true)));
  for (const [letter, key] of [["a", "color_a"], ["b", "color_b"]]) {
    $(`color-${letter}`).addEventListener("input", event => {const value = event.target.value.toUpperCase(); $(`color-${letter}-hex`).value = value; $(`color-${letter}-hex`).removeAttribute("aria-invalid"); edit({[key]: value});});
    const hex = $(`color-${letter}-hex`);
    hex.addEventListener("input", () => {
      const value = hex.value.trim().toUpperCase();
      const valid = hexValid(value); hex.setAttribute("aria-invalid", String(!valid));
      if (valid) edit({[key]: value}); else {clearTimeout(statusTimer); updateDirtyStatus(); updateButtons();}
    });
    hex.addEventListener("blur", () => {if (hexValid(hex.value.trim())) {hex.value = hex.value.trim().toUpperCase(); hex.removeAttribute("aria-invalid");}});
    hex.addEventListener("keydown", event => {if (event.key === "Enter" && hexValid(hex.value.trim())) hex.blur();});
  }
  $("brightness").addEventListener("input", event => edit({brightness: Number(event.target.value)}));
  $("speed").addEventListener("input", event => edit({speed: Number(event.target.value)}));
  $("pause-button").addEventListener("click", () => {playing = !playing; if (!playing) {clearTimeout(debounceTimer); previewQueued = false; previewController?.abort();} else requestPreview(); updateButtons();});
  $("save-button").addEventListener("click", save); $("reset-button").addEventListener("click", reset); $("retry-button").addEventListener("click", loadState);
  $("device-button").addEventListener("click", toggleDevice);
  document.addEventListener("visibilitychange", () => {if (document.hidden) {previewQueued = false; previewController?.abort();} else if (playing) requestPreview();});
  window.addEventListener("pagehide", () => {clearTimeout(pollTimer); clearTimeout(devicePollTimer); clearTimeout(debounceTimer); previewQueued = false; previewController?.abort();});

  createPreview(); syncForm(); loadState(); poll(); pollDevice();
})();
