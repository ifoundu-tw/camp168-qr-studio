
(function () {
  'use strict';

  const $ = id => document.getElementById(id);
  if (globalThis.camp168AppVersion) {
    $('appVersion').textContent = 'v'+globalThis.camp168AppVersion;
    $('appVersion').hidden = false;
  }
  const desktop = globalThis.camp168SystemFonts ? window.chrome?.webview : null;
  if (globalThis.camp168SystemFonts?.length) {
    for (const select of [$('fontFamily'),$('barcodeFont')]) {
      const group = document.createElement('optgroup');
      group.label = '本機已安裝字型';
      for (const entry of globalThis.camp168SystemFonts) {
        group.append(new Option(entry.label,'local:'+entry.family));
      }
      select.append(group);
    }
  }
  const controls = [...document.querySelectorAll('[data-setting]')];
  const barcodeControls = [...document.querySelectorAll('[data-barcode-setting]')];
  const barcodeControlValue = el => el.type === 'checkbox' ? el.checked : el.type === 'number' ? el.valueAsNumber : el.value;
  const barcodeDefaults = Object.fromEntries(barcodeControls.map(el=>[el.dataset.barcodeSetting,barcodeControlValue(el)]));
  let barcodeStyle = {...barcodeDefaults};
  let barcodeImport;
  function barcodeSettingsError() {
    let error = '';
    for (const el of barcodeControls) {
      const invalid = !el.closest('[hidden]') && (!el.validity.valid ||
        (el.type === 'number' && (el.value === '' || !Number.isFinite(el.valueAsNumber))));
      if (invalid) el.setAttribute('aria-invalid','true');
      else el.removeAttribute('aria-invalid');
      if (!invalid || error) continue;
      const name = el.closest('label')?.firstChild.textContent.trim() || '條碼設定';
      error = el.value === '' || el.validity.badInput ? name+'請輸入數值。'
        : el.validity.rangeUnderflow || el.validity.rangeOverflow ? name+'需介於 '+el.min+' 到 '+el.max+'。'
        : el.validity.stepMismatch ? name+'請依 '+(el.step || '1')+' 為單位輸入。' : name+'的數值不正確。';
    }
    return error;
  }
  const paneButtons = [...document.querySelectorAll('[data-pane-target]')];
  const narrowView = matchMedia('(max-width: 699px)');
  const shell = document.querySelector('.app-shell');
  function selectPane(pane) {
    shell.dataset.pane = pane;
    for (const button of paneButtons) button.setAttribute('aria-pressed',button.dataset.paneTarget===pane);
  }
  paneButtons.forEach(button=>button.addEventListener('click',()=>selectPane(button.dataset.paneTarget)));
  narrowView.addEventListener('change',({matches})=>{
    if (!matches && shell.dataset.pane === 'preview') selectPane('content');
  });
  const core = CampQR;
  const {UserError,errorMessage} = core;
  const storageKey = 'camp168-qr-templates-v1';
  const svgType = 'image/svg+xml';
  let mode = 'batch', settings = core.presetAt(0), activePreset = 0;
  let items = [], activeItem = '', inputBlocked = false, busy = false;
  let renderedUrl, validationTimer, editRevision = 0, decoderPromise, scanRevision = 0;
  let cacheKey, cacheEncoder;
  const enums = new Map(controls.filter(el => el.tagName === 'SELECT')
    .map(el => [el.dataset.setting, [...el.options].map(option => option.value)]));
  // A slow native reply may outlive an in-place page replacement. Start
  // each page in a different range of positive Int32 request identifiers.
  let requestId = globalThis.camp168UpdateBridge ? crypto.getRandomValues(new Uint32Array(1))[0] >>> 2 : 0;
  const desktopRequests = new Map();
  desktop?.addEventListener('message', ({data}) => {
    const pending = desktopRequests.get(data.id);
    if (!pending) return;
    desktopRequests.delete(data.id);
    clearTimeout(pending.timer);
    if (data.error) pending.reject(new UserError(data.error));
    else pending.resolve(data.value);
  });
  function desktopRequest(action, argumentsForAction = {}, files, timeoutMs = 0) {
    const id = ++requestId;
    return new Promise((resolve,reject) => {
      const timer = timeoutMs ? setTimeout(() => {
        desktopRequests.delete(id);
        reject(new UserError('等候小工具回應逾時。'));
      },timeoutMs) : undefined;
      desktopRequests.set(id,{resolve,reject,timer});
      try {
        const message = JSON.stringify({id,action,...argumentsForAction});
        if (files) desktop.postMessageWithAdditionalObjects(message,files);
        else desktop.postMessage(message);
      }
      catch (error) { clearTimeout(timer); desktopRequests.delete(id); reject(error); }
    });
  }
  if (desktop && globalThis.camp168AppVersion) {
    const trigger = $('openUpdate'), dialog = $('updateDialog'), action = $('updateAction');
    const close = $('updateClose'), bar = $('updateProgress');
    const stages = new Set(['downloading','verifying','verified','installing','restarting']);
    const descriptions = {
      checking:'正在檢查新版本…', downloading:'正在下載更新…', verifying:'正在驗證更新檔…',
      verified:'驗證完成，準備套用更新…', installing:'正在套用更新…',
      restarting:'正在啟動更新助手…', active:'更新完成。', error:'無法完成更新。請重新檢查。'
    };
    // The native download has a two-minute limit. Slow operations have
    // separate IDs and deadlines from the short, read-only status probes.
    const limits = {status:3500, check:20000, download:150000, install:120000};
    const states = new Set([...stages,'idle','checking','current','available','active','error','disabled','pending']);
    const wait = ms => new Promise(resolve => setTimeout(resolve,ms));
    async function ask(command) {
      const info = await desktopRequest('studioUpdate',{command},undefined,limits[command]);
      if (!states.has(info?.state)) throw new Error();
      return info;
    }
    const mb = bytes => (bytes / 1048576).toFixed(1) + ' MB';
    let turn = 0, locked = false, latest = '', waitUntil = 0;
    function showUpdate({state,current,latest:version,message,pluginPending,downloaded,total,percent,mode,retryInstall}) {
      if (stages.has(state) && !locked)
        waitUntil = Date.now() + (state === 'downloading' ? limits.download : limits.install);
      locked = stages.has(state);
      dialog.dataset.state = state;
      dialog.dataset.mode = mode || '';
      dialog.setAttribute('aria-busy',String(locked));
      if (locked) dialog.setAttribute('closedby','none');
      else dialog.removeAttribute('closedby');
      close.disabled = locked;
      $('updateTitle').textContent = locked ? '正在更新小工具' : '檢查更新';
      $('updateCurrent').textContent = 'v' + (current || globalThis.camp168AppVersion);
      if (version !== undefined) latest = version;
      $('updateLatest').textContent = latest ? 'v' + latest : '';
      $('updateLatest').parentElement.hidden = !latest;
      $('updateStatus').textContent = message || descriptions[state] || '';
      $('updateWarning').hidden = state !== 'available';
      $('updatePlugin').hidden = !pluginPending;
      const restart = mode === 'restart' || state === 'restarting';
      $('updateMode').textContent = restart ? '更新助手會自動關閉小工具，完成後再重新開啟。' : '更新會在目前視窗完成。';
      $('updateMode').hidden = !locked || (!restart && mode !== 'hot');
      $('updateMeter').hidden = !locked && state !== 'checking';
      const measured = state === 'downloading' && Number.isFinite(percent) && percent >= 0 && percent <= 100;
      if (measured) bar.value = percent;
      else bar.removeAttribute('value');
      $('updatePercent').textContent = measured ? percent + '%' : '';
      $('updateBytes').textContent = locked && Number.isFinite(downloaded) && downloaded >= 0 &&
        Number.isFinite(total) && total > 0 ? mb(downloaded) + ' / ' + mb(total) : '';
      const retry = state === 'error' && retryInstall === true;
      action.dataset.command = retry ? 'install' : state === 'available' ? 'download' : ['error','active'].includes(state) ? 'check' : '';
      action.textContent = retry ? '重試更新' : state === 'available' ? '立即更新' : state === 'error' ? '重新檢查' : '檢查更新';
      action.disabled = action.hidden = !action.dataset.command;
    }
    async function readStatus(seq) {
      // A lost reply is not a failed installation. Keep the modal locked
      // through the native job's time budget and only repeat read-only probes.
      const deadline = Math.max(waitUntil,Date.now()+20000);
      while (seq === turn) {
        try { return await ask('status'); }
        catch {
          if (seq !== turn || !locked || Date.now() >= deadline) throw new Error();
          $('updateStatus').textContent = '正在重新連線確認更新進度，請稍候…';
          await wait(750);
        }
      }
      throw new Error();
    }
    async function operate(command,seq) {
      if (command === 'install') waitUntil = Date.now()+limits.install;
      let watching = true, polling = false;
      const timer = setInterval(async () => {
        if (polling || seq !== turn) return;
        polling = true;
        try {
          const info = await ask('status');
          // A late poll never completes an operation or starts installation.
          if (watching && seq === turn && stages.has(info.state)) showUpdate(info);
        } catch { /* The command itself still owns the final response. */ }
        finally { polling = false; }
      },250);
      try { return await ask(command); }
      catch (error) { if (seq !== turn || !locked) throw error; }
      finally { watching = false; clearInterval(timer); }
      return readStatus(seq);
    }
    async function requestUpdate(command,resume) {
      if (locked || !command) return;
      const seq = ++turn;
      if (!globalThis.camp168UpdateBridge) {
        showUpdate({state:'disabled',message:'本機開發模式使用熱更新。攜出到其他電腦後，可用一般模式檢查更新。'});
        return;
      }
      try {
        let info = resume;
        if (!info && command === 'status') {
          showUpdate({state:'checking',latest:'',message:'正在讀取版本…'});
          info = await ask('status');
          if (seq !== turn) return;
          if (['idle','current'].includes(info.state)) { info = null; command = 'check'; }
        }
        if (!info) {
          if (command === 'install') showUpdate({state:'installing',mode:dialog.dataset.mode});
          else showUpdate(command === 'download' ? {state:'downloading'} : {state:'checking',latest:''});
          info = await operate(command,seq);
        }
        let installing = command === 'install' || ['installing','restarting'].includes(info.state);
        const checkDeadline = Date.now()+limits.check;
        while (seq === turn) {
          showUpdate(info);
          if (!locked && info.state !== 'checking') return;
          if (info.state === 'checking' && Date.now() >= checkDeadline) throw new Error();
          if (info.state === 'verified') {
            if (installing) {
              showUpdate({...info,state:'error',retryInstall:true,message:'尚未套用已驗證的更新檔。請重試更新。'});
              return;
            }
            installing = true;
            showUpdate({...info,state:'installing',message:''});
            info = await operate('install',seq);
          } else {
            // Rejoin an accepted update after the host replaces this page.
            await wait(250);
            if (seq !== turn) return;
            info = await readStatus(seq);
          }
        }
      } catch {
        if (seq === turn) showUpdate({state:'error',message:locked
          ? '長時間無法確認更新進度，請先重新檢查版本。' : '無法完成更新。請重新檢查。'});
      }
    }
    trigger.hidden = false;
    trigger.addEventListener('click', () => {
      if (dialog.open || locked) return;
      dialog.showModal();
      void requestUpdate('status');
    });
    action.addEventListener('click', () => void requestUpdate(action.dataset.command));
    const preventClose = event => { if (locked) event.preventDefault(); };
    // Repeated Escape presses can produce a non-cancelable native dialog
    // close request. Consume the key before the browser handles it.
    window.addEventListener('keydown',event => {
      if (locked && dialog.open && event.key === 'Escape') {
        event.preventDefault();
        event.stopImmediatePropagation();
      }
    },true);
    dialog.addEventListener('cancel',preventClose);
    dialog.addEventListener('submit',preventClose);
    dialog.addEventListener('close',() => {
      if (dialog.open) return;
      if (locked) dialog.showModal();
      else turn++;
    });
    // Startup is a local status read only. Never initiate a release check,
    // download or new installation without a previous explicit acceptance.
    if (globalThis.camp168UpdateBridge) ask('status').then(info => {
      if (turn || dialog.open || !stages.has(info.state)) return;
      dialog.showModal();
      void requestUpdate('status',info);
    }).catch(() => {});
  }
  CampMomo.init(desktop,desktopRequest);

  const singleFields = {
    url: '<label>網址<input id="singleMain" type="url" placeholder="https://example.com"></label>',
    text: '<label>文字<textarea id="singleMain" rows="3"></textarea></label>',
    wifi: '<div class="settings-grid"><label>網路名稱<input id="singleMain"></label><label>加密<select id="singleSecurity"><option value="WPA">WPA / WPA2</option><option value="WEP">WEP</option><option value="nopass">開放網路</option></select></label><label>密碼<input id="singleExtra" type="password"></label></div>',
    email: '<div class="settings-grid"><label>收件人<input id="singleMain" type="email"></label><label>主旨<input id="singleExtra"></label><label>內容<textarea id="singleBody" rows="2"></textarea></label></div>',
    phone: '<label>電話號碼<input type="tel" id="singleMain" placeholder="+886912345678"></label>',
    sms: '<div class="settings-grid"><label>電話號碼<input type="tel" id="singleMain"></label><label>簡訊內容<textarea id="singleExtra" rows="2"></textarea></label></div>'
  };
  const value = id => $(id)?.value ?? '';
  const itemNow = () => items.find(item => item.name === activeItem);
  const status = (id, text) => { $(id).textContent = text; $(id).hidden = !text; };

  function buildBarcodeList() {
    const groups = {
      common:'BarcodeOcean 選單與二維碼',
      linear:'其他一維條碼',
      matrix:'其他二維與堆疊式條碼',
      postal:'郵政條碼'
    };
    for (const [kind,label] of Object.entries(groups)) {
      const group = document.createElement('optgroup');
      group.label = label;
      for (const entry of CampBarcode.catalog) {
        if ((entry.common ? 'common' : entry.kind) === kind) group.append(new Option(entry.label,entry.id));
      }
      $('barcodeType').append(group);
    }
  }

  function barcodeFields() {
    const spec = CampBarcode.get(value('barcodeType'));
    $('barcodeContent').placeholder = spec.sample;
    $('barcodeHint').textContent = spec.hint || '可用「帶入範例」查看此碼種的資料格式。';
    $('barcodeHeightField').hidden = spec.kind !== 'linear';
    $('barcodeTextFields').hidden = spec.kind === 'matrix';
    $('barcodeTextSettings').hidden = !barcodeStyle.text;
  }

  function syncSettings() {
    for (const el of controls) {
      if (el.type === 'checkbox') el.checked = settings[el.dataset.setting];
      else el.value = settings[el.dataset.setting];
    }
    syncFields();
  }

  function syncFields() {
    $('widthValue').value = settings.width + '%';
    $('xValue').value = settings.x + '%';
    $('yValue').value = settings.y + '%';
    $('ink2Field').hidden = settings.paint === 'solid';
    $('angleField').hidden = settings.paint !== 'linear';
    $('textField').hidden = settings.center !== 'text';
    $('logoField').hidden = settings.center !== 'logo';
    const hasText = settings.center === 'digits' || settings.center === 'text';
    $('fontField').hidden = !hasText;
    $('fontSizeField').hidden = !hasText;
    $('presetName').textContent = activePreset === null ? '自訂' : core.presets[activePreset].name;
    [...$('presets').children].forEach((button,i) => button.setAttribute('aria-pressed', i === activePreset));
  }

  function buildPresets() {
    const [example] = core.parseBatch('ntg247',core.defaultBase).items;
    const qr = core.makeEncoder(example.target,core.defaults);
    core.presets.forEach((preset, i) => {
      const button = document.createElement('button');
      button.type = 'button';
      button.title = preset.name;
      button.setAttribute('aria-label', preset.name);
      const swatch = document.createElement('span');
      swatch.className = 'swatch';
      swatch.setAttribute('aria-hidden','true');
      swatch.innerHTML = core.svgFor(example,core.presetAt(i),null,qr);
      // Gradient IDs must be unique when several SVG previews share the page.
      const gradient = swatch.querySelector('defs > linearGradient');
      if (gradient) {
        gradient.id = 'preset-colors-'+i;
        swatch.querySelector('[fill="url(#colors)"]').setAttribute('fill','url(#'+gradient.id+')');
      }
      button.append(swatch);
      button.addEventListener('click', () => {
        const retained = {center:settings.center, text:settings.text, logo:settings.logo,
          width:settings.width, fontSize:settings.fontSize};
        if (settings.font.startsWith('local:')) retained.font = settings.font;
        settings = {...core.presetAt(i), ...retained};
        activePreset = i;
        syncSettings();
        render();
      });
      $('presets').append(button);
    });
  }

  function refreshItems() {
    let error = '';
    if (mode === 'batch') {
      const parsed = core.parseBatch(value('suffix'), value('base'));
      items = parsed.items;
      if (parsed.badBase) error = '請輸入有效的商品網址前綴。可用 {suffix} 指定替換位置。';
      if (parsed.invalid.length) error += (error ? ' ' : '') + '請修正尾綴：' + parsed.invalid.slice(0,8).join('、') + (parsed.invalid.length > 8 ? ' 等' : '') + '。';
      $('count').textContent = items.length + ' 筆' + (parsed.duplicates ? '，已合併 ' + parsed.duplicates + ' 筆重複' : '');
    } else if (mode === 'barcode') {
      const id = value('barcodeType');
      const input = value('barcodeContent');
      const rows = (barcodeImport?.input === input ? barcodeImport.rows : input.split(/\r?\n/))
        .filter(row=>row.trim().length);
      items = rows.map((target,index)=>({target,barcode:id,name:id+'-'+String(index+1).padStart(3,'0')}));
      $('barcodeCount').textContent = items.length+' 筆';
    } else {
      try {
        const target = core.singleTarget(value('contentType'), {
          main:value('singleMain'),extra:value('singleExtra'),body:value('singleBody'),security:value('singleSecurity')
        });
        items = target ? [{name:'camp168-qr',target,digits:''}] : [];
      } catch (e) {
        items = [];
        error = errorMessage(e,'無法處理這筆資料。請檢查內容格式。');
      }
    }
    inputBlocked = Boolean(error);
    status('inputError',error);
    if (!itemNow()) activeItem = items[0]?.name || '';
    $('previewItem').replaceChildren(...items.map((item,index) => new Option(
      mode === 'single' ? '單筆 QR Code' : item.barcode ? (index+1)+' · '+item.target.slice(0,70).replace(/\s+/g,' ') : item.name,
      item.name, false, item.name === activeItem
    )));
    $('previewItem').disabled = items.length < 2;
    render();
  }

  function updateButtons() {
    $('downloadOne').disabled = busy || !$('qrImage').getAttribute('src');
    $('downloadAll').disabled = busy || !items.length || inputBlocked || (mode === 'barcode' && Boolean(barcodeSettingsError()));
  }

  function syncFontSize({actual = 0,fit = 0} = {}) {
    const slider = document.querySelector('[data-setting="fontSize"]');
    slider.disabled = !actual;
    slider.value = settings.fontSize;
    const label = !actual ? '—' : (settings.fontSize ? '' : '自動 · ')+actual+' px';
    slider.setAttribute('aria-valuetext',label);
    $('fontSizeValue').value = label;
    let hint = '最左為自動，手動可調至 '+slider.max+' px。';
    if (actual > fit) {
      const width = Number(value('size'));
      const wider = [...$('size').options].find(option=>fit*Number(option.value) >= actual*width);
      hint = wider ? '文字可能超出白底，建議將影像寬度改為 '+wider.textContent+'。'
        : '文字可能超出白底，請確認預覽及掃描結果。';
    }
    $('fontSizeHint').textContent = hint;
  }

  function showVerification(state, message = '', hint = '') {
    $('stage').dataset.verification = state;
    $('verification').dataset.state = state;
    $('verification').hidden = !message;
    $('verifyStatus').textContent = message;
    status('verifyHint',hint);
  }

  function render({keepDownloads = false} = {}) {
    const revision = ++editRevision;
    clearTimeout(validationTimer);
    if (!keepDownloads && !busy) {
      status('exportStatus','');
      clearFileList();
    }
    const item = itemNow();
    $('stage').dataset.mode = mode;
    $('target').textContent = item?.target || '';
    if (renderedUrl) URL.revokeObjectURL(renderedUrl);
    $('qrImage').removeAttribute('src');
    $('qrImage').hidden = true;
    $('empty').hidden = false;
    $('empty').textContent = mode === 'barcode' ? '輸入內容後顯示條碼' : '輸入內容後顯示 QR Code';
    if (!item) { showVerification(''); syncFontSize(); updateButtons(); return; }

    let svg, barcodeSpec;
    try {
      const size = Number(value('size'));
      if (item.barcode) {
        const settingError = barcodeSettingsError();
        if (settingError) throw new UserError(settingError);
        barcodeSpec = CampBarcode.get(item.barcode);
        svg = svgBlob(item,barcodeStyle,size);
      } else {
        const key = JSON.stringify([item.target,settings.ecc,settings.version]);
        if (key !== cacheKey) {
          cacheEncoder = core.makeEncoder(item.target,settings);
          cacheKey = key;
        }
        syncFontSize(core.fontSizing(item,settings,cacheEncoder,size));
        svg = svgBlob(item,settings,size,cacheEncoder);
      }
    } catch (e) {
      syncFontSize();
      $('empty').textContent = item.barcode ? '目前設定無法產生條碼' : '目前設定無法產生 QR Code';
      const fallback = item.barcode ? '請核對資料格式與條碼設定，再重新預覽。' : '請檢查內容與 QR Code 設定，再重新預覽。';
      showVerification('fail',$('empty').textContent,errorMessage(e,fallback));
      updateButtons();
      return;
    }
    renderedUrl = URL.createObjectURL(svg);
    $('qrImage').src = renderedUrl;
    $('qrImage').alt = item.name + (item.barcode ? ' 的條碼' : ' 的 QR Code');
    $('qrImage').hidden = false;
    $('empty').hidden = true;
    updateButtons();
    if (barcodeSpec && !barcodeSpec.scan) {
      showVerification('ready','已產生條碼','這個碼種請使用相容的掃描器驗證。');
      return;
    }
    showVerification('pending',item.barcode ? '正在掃描這張條碼…' : '正在掃描這張 QR Code…');
    const format = value('format');
    validationTimer = setTimeout(async () => {
      try {
        const output = await renderOutput(svg,format);
        const decoded = barcodeSpec ? (await decodeImage(output,1,Infinity,[barcodeSpec.scan])).find(code=>code.isValid) : null;
        const matches = barcodeSpec ? Boolean(decoded) : await verify(output,item.target);
        if (revision !== editRevision) return;
        if (matches) showVerification('pass','已通過解碼',decoded ? '讀取結果：'+decoded.text : '');
        else showVerification('fail','掃描失敗',
          barcodeSpec ? '試著提高顏色對比、增加留白或選擇較大的圖檔尺寸。' :
            '試著縮小中央文字或白底、加大影像寬度，或將容錯等級調為 H。');
      } catch {
        if (revision === editRevision) showVerification('fail','無法完成掃描檢查','請重新預覽或換一種匯出格式再試。');
      }
    },180);
  }

  const svgBlob = (item,s,size,encoder) => new Blob([item.barcode
    ? CampBarcode.render(CampBarcode.get(item.barcode),item.target,s,size)
    : core.svgFor(item,s,size,encoder)],{type:svgType});

  function loadDecoder() {
    if (typeof CampQRRead === 'function') return Promise.resolve(CampQRRead);
    if (!decoderPromise) decoderPromise = new Promise((resolve,reject) => {
      const script = document.createElement('script');
      script.src = 'vendor/reader.js';
      script.onload = () => typeof CampQRRead === 'function' ? resolve(CampQRRead) : reject(new UserError('讀碼器無法啟動，請關閉程式後重開。'));
      script.onerror = () => reject(new UserError('讀碼器無法載入，請關閉程式後重開。'));
      document.head.append(script);
    }).catch(error => { decoderPromise = undefined; throw error; });
    return decoderPromise;
  }

  async function rasterize(blob, maxSize, white = false) {
    const url = URL.createObjectURL(blob);
    try {
      const image = new Image();
      image.src = url;
      await image.decode();
      const scale = Math.min(1,maxSize/Math.max(image.naturalWidth,image.naturalHeight));
      const canvas = document.createElement('canvas');
      canvas.width = Math.max(1,Math.round(image.naturalWidth*scale));
      canvas.height = Math.max(1,Math.round(image.naturalHeight*scale));
      const context = canvas.getContext('2d',{willReadFrequently:white});
      if (white) { context.fillStyle = '#fff'; context.fillRect(0,0,canvas.width,canvas.height); }
      context.drawImage(image,0,0,canvas.width,canvas.height);
      return canvas;
    } finally { URL.revokeObjectURL(url); }
  }

  async function decodeImage(blob,max = 1,maxSize = 1600,formats) {
    const [reader,canvas] = await Promise.all([loadDecoder(),rasterize(blob,maxSize,true)]);
    const data = canvas.getContext('2d').getImageData(0,0,canvas.width,canvas.height);
    return reader(data,max,formats);
  }

  async function verify(blob,target) {
    const results = await decodeImage(blob,1,Infinity);
    return results.some(result => result.isValid && result.text === target);
  }

  function toPng(canvas) {
    return new Promise((resolve,reject) => canvas.toBlob(blob => {
      if (blob) resolve(blob);
      else reject(new UserError('無法產生 PNG 圖檔，請試著縮小影像尺寸。'));
    },'image/png'));
  }

  async function renderOutput(svg,format) {
    return format === 'svg' ? svg : toPng(await rasterize(svg,Infinity));
  }

  async function fileFor(item,s,format,size) {
    const blob = await renderOutput(svgBlob(item,s,size),format);
    if (!item.barcode && !await verify(blob,item.target)) {
      throw new UserError('圖檔未通過解碼。請縮小中央文字或白底、加大影像寬度，或提高容錯等級。');
    }
    return {name:item.name+'.'+format,blob};
  }

  function saveBlob(blob,name) {
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = name;
    document.body.append(a);
    a.click();
    a.remove();
    setTimeout(() => URL.revokeObjectURL(url),60000);
  }

  function clearFileList() {
    const list = $('fileList');
    list.querySelectorAll('a').forEach(a => URL.revokeObjectURL(a.href));
    list.replaceChildren();
    list.hidden = true;
  }

  function listFile(file) {
    const link = document.createElement('a');
    link.href = URL.createObjectURL(file.blob);
    link.download = file.name;
    link.textContent = file.name;
    $('fileList').append(link);
    $('fileList').hidden = false;
  }

  async function availableHandle(directory, name) {
    const dot = name.lastIndexOf('.');
    for (let index=0; ; index++) {
      const candidate = index ? name.slice(0,dot)+'-'+(index+1)+name.slice(dot) : name;
      try {
        await directory.getFileHandle(candidate);
      } catch (error) {
        if (error.name === 'NotFoundError') return directory.getFileHandle(candidate,{create:true});
        if (error.name !== 'TypeMismatchError') throw error;
      }
    }
  }

  function encodeFile(blob) {
    return new Promise((resolve,reject) => {
      const reader = new FileReader();
      reader.onload = () => resolve(reader.result.split(',',2)[1]);
      reader.onerror = () => reject(reader.error);
      reader.readAsDataURL(blob);
    });
  }

  async function exportFiles(all) {
    if (busy) return;
    if (mode === 'barcode' && barcodeSettingsError()) return;
    const selected = all ? [...items] : [itemNow()].filter(Boolean);
    if (!selected.length) return;
    const format = value('format'), size = Number(value('size')), look = {...(mode === 'barcode' ? barcodeStyle : settings)};
    clearFileList();
    busy = true;
    updateButtons();
    let directory;
    let desktopFolder = false;
    try {
      if (all && desktop) {
        desktopFolder = await desktopRequest('selectFolder');
        if (!desktopFolder) {
          status('exportStatus','已取消資料夾選擇。');
          return;
        }
      } else if (all && typeof window.showDirectoryPicker === 'function') {
        try {
          directory = await window.showDirectoryPicker({id:'camp168-qr-export',mode:'readwrite'});
        } catch (err) {
          if (err.name === 'AbortError') {
            status('exportStatus','已取消資料夾選擇。');
            return;
          }
        }
      }
      const failed = [];
      let listed = 0, written = 0;
      for (let i=0; i<selected.length; i++) {
        const item = selected[i];
        status('exportStatus','正在處理 '+(i+1)+' / '+selected.length+'…');
        let file;
        try {
          file = await fileFor(item,look,format,size);
        } catch (e) {
          if (!all) throw e;
          failed.push(item.name+'：'+errorMessage(e,'無法產生或驗證此圖檔。請確認資料格式與匯出設定。'));
          continue;
        }
        if (!all) saveBlob(file.blob,file.name);
        else if (desktopFolder) {
          try {
            await desktopRequest('writeFile',{name:file.name,data:await encodeFile(file.blob)});
            written++;
          } catch {
            listFile(file);
            listed++;
          }
        }
        else if (directory) {
          try {
            const handle = await availableHandle(directory,file.name);
            const stream = await handle.createWritable();
            try {
              await stream.write(file.blob);
              await stream.close();
            } catch (error) {
              await stream.abort().catch(() => {});
              throw error;
            }
            written++;
          } catch {
            listFile(file);
            listed++;
          }
        } else {
          listFile(file);
          listed++;
        }
      }
      let message = all ? [written ? '已儲存 '+written+' 張。' : '',listed ? '下方可逐張下載 '+listed+' 張。' : ''].join('') : '已下載 '+selected[0].name+'.'+format+'。';
      if (failed.length) {
        message += '產生或驗碼失敗 '+failed.length+' 張。\n'+failed.slice(0,5).join('\n');
        if (failed.length > 5) message += '\n另有 '+(failed.length-5)+' 張失敗。';
      }
      status('exportStatus',message);
    } catch (error) {
      status('exportStatus',errorMessage(error,'無法匯出圖檔。請檢查資料夾權限和匯出設定。'));
    } finally {
      busy = false;
      updateButtons();
    }
  }

  function safeSettings(raw) {
    if (!raw || typeof raw !== 'object' || Array.isArray(raw)) throw new UserError('設定格式有誤。');
    const clean = {...core.defaults};
    for (const el of controls) {
      const key = el.dataset.setting, candidate = raw[key];
      if (candidate === undefined) continue;
      if (enums.has(key)) {
        if (enums.get(key).includes(candidate)) clean[key] = candidate;
      } else if (el.type === 'color') {
        if (/^#[0-9a-f]{6}$/i.test(candidate)) clean[key] = candidate;
      } else if (el.type === 'checkbox') {
        if (typeof candidate === 'boolean') clean[key] = candidate;
      } else if (el.type === 'number' || el.type === 'range') {
        if (typeof candidate === 'number' && Number.isInteger(candidate) &&
          candidate >= Number(el.min) && candidate <= Number(el.max)) clean[key] = candidate;
      } else if (typeof candidate === 'string') clean[key] = candidate.slice(0,el.maxLength);
    }
    if (typeof raw.logo === 'string' && raw.logo.length < 2000000 &&
        /^data:image\/png;base64,[a-z0-9+/=]+$/i.test(raw.logo)) clean.logo = raw.logo;
    return clean;
  }

  function templates() {
    try { const records = JSON.parse(localStorage.getItem(storageKey) || '[]'); return Array.isArray(records) ? records : []; }
    catch { return []; }
  }

  function refreshTemplates(name = '') {
    $('savedTemplates').replaceChildren(new Option('選擇已儲存的模板',''),
      ...templates().map(record => new Option(record.name,record.name,false,record.name===name)));
  }

  function applyImported(raw) {
    settings = safeSettings(raw);
    activePreset = null;
    syncSettings();
    render();
  }

  let largeQrWidth;
  document.querySelectorAll('[data-mode]').forEach(button => button.addEventListener('click',() => {
    mode = button.dataset.mode;
    const size = $('size');
    if (mode === 'barcode' && size.selectedOptions[0]?.hasAttribute('data-qr-only')) {
      largeQrWidth = size.value;
      size.value = '2048';
    } else if (mode !== 'barcode' && largeQrWidth) {
      size.value = largeQrWidth;
      largeQrWidth = undefined;
    }
    for (const option of size.querySelectorAll('[data-qr-only]')) option.hidden = mode === 'barcode';
    document.querySelectorAll('[data-mode]').forEach(option => option.setAttribute('aria-pressed',option===button));
    $('batchFields').hidden = mode !== 'batch';
    $('singleFields').hidden = mode !== 'single';
    $('barcodeFields').hidden = mode !== 'barcode';
    $('qrDesign').hidden = mode === 'barcode';
    $('barcodeDesign').hidden = mode !== 'barcode';
    $('downloadAll').hidden = mode === 'single';
    refreshItems();
  }));

  document.querySelectorAll('[data-tab]').forEach(button => button.addEventListener('click',() => {
    document.querySelectorAll('[data-tab]').forEach(option => {
      option.setAttribute('aria-pressed',option===button);
      $(option.dataset.tab+'Tab').hidden = option !== button;
    });
  }));

  for (const el of controls) el.addEventListener('input',() => {
    const key = el.dataset.setting;
    if (!el.validity.valid) return;
    if (el.type === 'range' || el.type === 'number') {
      if (el.value === '') return;
      settings[key] = el.valueAsNumber;
    } else if (el.type === 'checkbox') settings[key] = el.checked;
    else settings[key] = el.value;
    activePreset = null;
    syncFields();
    render();
  });

  $('reset').addEventListener('click',() => {
    activePreset = 0;
    settings = core.presetAt(0);
    $('logo').value = '';
    syncSettings();
    render();
  });

  $('logo').addEventListener('change',async () => {
    const file = $('logo').files[0];
    if (!file) return;
    try {
      const canvas = await rasterize(file,288);
      settings = {...settings,logo:canvas.toDataURL('image/png'),center:'logo'};
      activePreset = null;
      syncSettings();
      render();
    } catch { status('exportStatus','無法讀取這張 Logo 圖片。'); }
  });

  $('suffixFile').addEventListener('change',async () => {
    const file = $('suffixFile').files[0];
    if (!file) return;
    try {
      $('suffix').value = await file.text();
      refreshItems();
    } catch { status('inputError','無法讀取這份清單。'); }
    $('suffixFile').value = '';
  });

  for (const el of barcodeControls) el.addEventListener('input',() => {
    if (!el.validity.valid || (el.type === 'number' && el.value === '')) { render(); return; }
    barcodeStyle[el.dataset.barcodeSetting] = barcodeControlValue(el);
    if (el.dataset.barcodeSetting === 'text') $('barcodeTextSettings').hidden = !barcodeStyle.text;
    render();
  });

  $('resetBarcode').addEventListener('click',() => {
    barcodeStyle = {...barcodeDefaults};
    $('barcodeTextSettings').hidden = !barcodeStyle.text;
    for (const el of barcodeControls) {
      const setting = barcodeStyle[el.dataset.barcodeSetting];
      if (el.type === 'checkbox') el.checked = setting;
      else el.value = setting;
    }
    render();
  });

  $('barcodeType').addEventListener('change',() => {
    barcodeFields();
    refreshItems();
  });
  $('barcodeExample').addEventListener('click',() => {
    const {sample} = CampBarcode.get(value('barcodeType'));
    $('barcodeContent').value = sample;
    barcodeImport = {input:value('barcodeContent'),rows:[sample]};
    refreshItems();
  });
  $('barcodeContent').addEventListener('input',() => {
    barcodeImport = undefined;
    refreshItems();
  });
  $('barcodeFile').addEventListener('change',async () => {
    const file = $('barcodeFile').files[0];
    if (!file) return;
    try {
      const raw = (await file.text()).replace(/^\uFEFF/,'');
      if (/\.csv$/i.test(file.name)) {
        const rows = CampBarcode.csvRows(raw);
        $('barcodeContent').value = rows.join('\n');
        barcodeImport = {input:value('barcodeContent'),rows};
      } else {
        $('barcodeContent').value = raw;
        barcodeImport = undefined;
      }
      refreshItems();
    } catch (error) { status('inputError',errorMessage(error,'無法匯入條碼清單。請確認檔案為可讀取的文字格式。')); }
    finally { $('barcodeFile').value = ''; }
  });

  $('contentType').addEventListener('change',() => {
    $('singleInputs').innerHTML = singleFields[value('contentType')];
    refreshItems();
  });

  ['base','suffix','singleInputs'].forEach(id => $(id).addEventListener('input',refreshItems));
  $('previewItem').addEventListener('change',() => { activeItem = value('previewItem'); render({keepDownloads:true}); });
  $('size').addEventListener('change',() => render());
  $('format').addEventListener('change',() => render());
  $('downloadOne').addEventListener('click',() => exportFiles(false));
  $('downloadAll').addEventListener('click',() => exportFiles(true));

  $('saveTemplate').addEventListener('click',() => {
    const name = value('templateName').trim();
    if (!name) { $('templateName').focus(); status('templateStatus','請填寫模板名稱。'); return; }
    try {
      const records = templates().filter(template => template.name !== name);
      localStorage.setItem(storageKey,JSON.stringify([...records,{name,settings}]));
      refreshTemplates(name);
      status('templateStatus','已儲存在這個瀏覽器。');
    } catch { status('templateStatus','瀏覽器無法儲存這份模板，可使用匯出 JSON。'); }
  });

  $('savedTemplates').addEventListener('change',() => {
    const record = templates().find(template => template.name === value('savedTemplates'));
    if (!record) return;
    $('templateName').value = record.name;
    try { applyImported(record.settings); status('templateStatus','已套用 '+record.name+'。'); }
    catch (error) { status('templateStatus',errorMessage(error,'無法套用這份模板。')); }
  });

  $('exportTemplate').addEventListener('click',() => {
    const name = value('templateName').trim() || 'CAMP168 樣式';
    const payload = JSON.stringify({name,settings},null,2);
    saveBlob(new Blob([payload],{type:'application/json'}),'camp168-qr-template.json');
  });

  $('templateFile').addEventListener('change',async () => {
    const file = $('templateFile').files[0];
    if (!file) return;
    try {
      if (file.size > 2500000) throw new UserError('設定檔太大。');
      const raw = JSON.parse(await file.text());
      applyImported(raw.settings);
      if (typeof raw.name === 'string') $('templateName').value = raw.name.slice(0,40);
      status('templateStatus','已套用匯入的樣式。');
    } catch (error) { status('templateStatus',errorMessage(error,'無法讀取設定檔。請確認檔案格式。')); }
    $('templateFile').value = '';
  });

  $('openScan').addEventListener('click',() => $('scanDialog').showModal());

  $('scanFile').addEventListener('change',async () => {
    const file = $('scanFile').files[0];
    if (!file) return;
    const revision = ++scanRevision;
    $('scanResults').replaceChildren();
    status('scanStatus','正在讀取…');
    try {
      const results = await decodeImage(file,12,1600,[]);
      if (revision !== scanRevision) return;
      const list = document.createElement('ul');
      for (const result of results.filter(result => result.isValid)) {
        const line = document.createElement('li');
        if (/^https?:\/\//i.test(result.text)) {
          const anchor = document.createElement('a');
          anchor.textContent = result.text;
          anchor.href = result.text;
          anchor.target = '_blank';
          anchor.rel = 'noopener noreferrer';
          line.append(anchor);
        } else line.textContent = result.text;
        line.prepend(document.createTextNode(result.format+' · '));
        list.append(line);
      }
      $('scanResults').append(list);
      status('scanStatus',list.children.length ? '讀取 '+list.children.length+' 個條碼' : '沒有讀到可辨識的條碼。');
    } catch (error) {
      if (revision === scanRevision) status('scanStatus',errorMessage(error,'無法讀取這張圖檔。請改用可正常開啟的 PNG 或 JPG 圖片。'));
    }
  });

  $('singleInputs').innerHTML = singleFields.url;
  buildBarcodeList();
  barcodeFields();
  $('barcodeContent').value = CampBarcode.get(value('barcodeType')).sample;
  buildPresets();
  syncSettings();
  refreshTemplates();
  refreshItems();
  globalThis.CampStudioHot?.mounted('codes');
})();
