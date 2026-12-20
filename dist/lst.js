(() => {
  'use strict';
  globalThis.CampLst?.disposeAll?.();
  const instances = new WeakMap(), mounted = new Set();
  const pages=['control','login','schedule','api','events'];
  const codes={
    renewed:'續約完成。','logged-in':'登入完成。','already-logged-in':'目前已登入且授權有效。',
    ready:'授權與續約就緒。',busy:'雷神塔正在處理操作，請稍後再試。',accepted:'已接受功能更新要求。',
    'frontend-updated':'畫面已熱更新。','frontend-current':'目前畫面已是最新版本。',
    'frontend-rejected':'畫面更新未通過驗證，已保留原畫面。','frontend-unavailable':'目前無法更新畫面。',
    'not-running':'認證引擎尚未就緒，按「立即開通」可在背景啟動並認證。',
    'login-not-configured':'請在「自動登入」儲存帳號與密碼。','otp-unavailable':'請在「自動登入」儲存 TOTP 金鑰。',
    'interactive-required':'認證尚未完成，請確認裝置審核或驗證器綁定狀態。','login-rejected':'伺服器拒絕登入，請檢查帳密與裝置授權。',
    pending:'裝置正在等待伺服器審核。',enroll:'這個帳號需要完成驗證器綁定。',
    cooldown:'驗證碼仍在冷卻時間，請稍後再試。','wait-next-code':'請等待下一組動態驗證碼。',
    unknown:'操作結果尚未確認，請先更新狀態。',unavailable:'認證服務目前無法使用，請更新狀態或查看日誌。',
    unauthorized:'本機操作未通過驗證。',opened:'已開啟日誌資料夾。',failed:'操作未完成，請先更新狀態。',
    'host-unavailable':'認證引擎尚未就緒，請稍後更新狀態。','settings-unavailable':'無法讀取已儲存設定，請使用原 Windows 帳戶。',
    'settings-invalid':'設定格式不正確，請檢查欄位內容。','operation-unavailable':'操作未完成，請更新狀態確認。',
    'response-invalid':'認證服務回應格式不正確。',generated:'API 金鑰已產生。',copied:'API 金鑰已複製。',
    revoked:'API 金鑰已撤銷。',disabled:'API 已停用。',missing:'尚未產生 API 金鑰。',
  };
  const labels={login:'尚未登入',loggedin:'已登入',logged_in:'已登入',pending:'等待裝置審核',enroll:'需要設定驗證器',code:'認證中',unknown:'尚未確認',
    ready:'續約就緒','sign-in-required':'需要登入','not-enabled':'等待啟用',expired:'已到期',busy:'處理中',cooldown:'冷卻中',
    'not-running':'未啟動',running:'執行中',renewed:'續約成功','already-logged-in':'授權有效','logged-in':'登入成功',
    'frontend-updated':'畫面已更新','frontend-current':'畫面已是最新','outside-window':'時段外','waiting-state':'等待狀態'};
  const eventLabels = {
    'session-start':'主控啟動','session-end':'主控結束','native-start':'認證引擎啟動','native-exit':'認證引擎退出',
    'unexpected-previous-end':'上一個工作階段未正常結束','session-ending':'Windows 準備登出或關機',
    'session-ended':'Windows 登出或關機','power-suspend':'電腦進入睡眠','power-resume':'電腦從睡眠喚醒',
    'shell-restarted':'Windows 系統匣重新建立','host-unhandled':'主控發生未處理例外',
    'runtime-reload':'功能模組重新載入','heartbeat':'背景心跳',
    'host.start':'主控啟動','host.ready':'主控就緒','host.exit':'主控結束','host.exit-request':'主控收到退出要求',
    'host.previous-session':'上一個工作階段檢查','host.unhandled':'主控發生未處理例外','host.ui-exception':'主控執行例外',
    'host.process-exit':'主控程序退出','host.tick.reload':'功能熱更新異常','host.run':'主控執行狀態',
    'native.start':'啟動認證引擎','native.state':'認證引擎狀態','shell.state':'Windows 桌面狀態',
    'shell.taskbar-created':'Windows 系統匣重新建立','os.session-ending':'Windows 準備登出或關機',
    'os.session-ended':'Windows 已登出或關機','os.power':'電腦電源狀態',
    'runtime.initial':'載入功能模組','runtime.load.start':'功能模組已載入','runtime.stop':'停止功能模組',
    'runtime.unload':'卸載功能模組','runtime.reload':'切換功能模組',
  };
  const reasons = {starting:'啟動中',running:'執行中',ready:'已就緒',exited:'程序已退出',initial:'初次記錄',
    restarted:'桌面程序已重啟',available:'桌面程序可用',missing:'暫時未找到桌面程序',observed:'已觀測到',
    suspend:'進入睡眠',resume:'從睡眠喚醒',logoff:'使用者登出',shutdown:'系統關機或重新啟動',
    terminating:'程序因例外結束',fatal:'致命例外',completed:'已完成',begin:'開始',failed:'失敗',
    'unexpected-previous-end':'前次未寫入正常結束紀錄，原因待確認',
    'unclean-after-update-request':'前次曾收到安裝更新的停止要求',
    'previous-state-invalid':'上一份心跳紀錄無法讀取',
    'native-exited':'原廠認證引擎已退出','native-not-observed':'無法再觀測到認證引擎',
    'not-observed':'未找到認證引擎','observation-unavailable':'無法觀測認證引擎',
    'runtime-reload-fatal':'功能模組更新失敗','ui-exception':'主控介面發生例外'};
  const safe=value=>typeof value==='string'?value.slice(0,180):typeof value==='number'?String(value):'';
  const label=value=>labels[value]||safe(value)||'尚未確認';
  function time(value){
    const parsed=new Date(value);if(!Number.isFinite(parsed.getTime()))return '時間未記錄';
    return new Intl.DateTimeFormat('zh-TW',{timeZone:'Asia/Taipei',month:'2-digit',day:'2-digit',hour:'2-digit',minute:'2-digit',second:'2-digit',hour12:false}).format(parsed);
  }
  function init(desktop,request,doc=document){
    if(instances.has(doc))return instances.get(doc);
    const $=id=>doc.getElementById(id),root=$('lstTool');if(!root)return null;
    const cleanups=[];
    const on=(element,type,callback)=>{element?.addEventListener(type,callback);cleanups.push(()=>element?.removeEventListener(type,callback));};
    const dirty={login:false,schedule:false},revision={login:0,schedule:0},loads={login:0,schedule:0,api:0};
    const settingsCache={login:null,schedule:null,api:null},settingsReads={login:null,schedule:null,api:null};
    let busy=false,reading=false,disposed=false,events=[],page=0,activePage='control',timer;
    let apiConfig={enabled:false,configured:false,address:''},apiLoaded=false,confirming=false;
    const active=()=>!root.hidden&&!doc.hidden;
    const status=(text,error=false)=>{$('lstStatus').textContent=text;$('lstStatus').classList.toggle('error',error);};
    const fieldStatus=(kind,text)=>{$(kind==='login'?'lstLoginMessage':'lstScheduleMessage').textContent=text;};
    const pageSize=()=>globalThis.innerHeight<600?1:2;
    function renderPagination(){
      const total=Math.ceil(events.length/pageSize());page=Math.min(page,Math.max(0,total-1));
      $('lstEventsPage').textContent=total?(page+1)+' / '+total:'0 / 0';
      $('lstEventsPrevious').disabled=!desktop||busy||page<=0;
      $('lstEventsNext').disabled=!desktop||busy||page+1>=total;
    }
    function syncSchedule(){
      const unrestricted=$('lstScheduleMode').value==='always';
      for(const input of [$('lstStart'),$('lstEnd'),...root.querySelectorAll('[data-lst-weekday]')])input.disabled=!desktop||busy||unrestricted;
    }
    function enableApi(){
      $('lstApiGenerate').hidden=apiConfig.enabled&&apiConfig.configured;
      $('lstApiGenerate').textContent=apiConfig.configured?'啟用 API':'產生金鑰';
      $('lstApiGenerate').disabled=!desktop||busy||!apiLoaded;
      $('lstApiCopy').disabled=!desktop||busy||!apiLoaded||!apiConfig.configured;
      $('lstApiRevoke').disabled=!desktop||busy||!apiLoaded||!apiConfig.configured;
      $('lstApiRevoke').hidden=confirming;
      $('lstApiConfirm').hidden=!confirming;
    }
    function enable(){
      for(const control of root.querySelectorAll('button:not([data-lst-page]),input,select'))control.disabled=!desktop||busy;
      syncSchedule();enableApi();renderPagination();
    }
    function render(next){
      const health=next?.health||{},diagnostic=next?.diagnostics||{};
      $('lstService').textContent=next?.available?'執行中':health.nativeState?label(health.nativeState):'尚未就緒';
      $('lstSession').textContent=label(diagnostic.screen);
      $('lstRenewal').textContent=label(diagnostic.renewal);
      $('lstSchedule').textContent=health.scheduleEnabled?(health.scheduleBlocked?'已暫停，請檢查日誌':health.scheduleLastCode==='outside-window'?'時段外，仍可優先開通':'已啟用'):'未啟用';
      $('lstLastResult').textContent=health.lastResult?label(health.lastResult):'尚無紀錄';
      $('lstVersion').textContent=safe(health.apiBuild||diagnostic.pageVersion)||'尚未讀取';
    }
    async function refresh(quiet=false){
      if(!desktop||reading||disposed)return;
      reading=true;
      try{
        const next=await request('lstState',{},undefined,18000);if(disposed)return;render(next);
        if(!busy&&!quiet)status(next?.lastError?codes[next.lastError]||'認證狀態需要檢查。':next?.available?'認證引擎已就緒。':codes['not-running'],Boolean(next?.lastError));
      }catch{if(!disposed&&!quiet)status('無法讀取雷神塔狀態。',true);}finally{reading=false;}
    }
    function renderApi(next){
      if(typeof next?.enabled!=='boolean'||typeof next?.configured!=='boolean')return;
      apiConfig={enabled:next.enabled,configured:next.configured,address:safe(next?.address)};apiLoaded=true;
      settingsCache.api={code:safe(next.code),...apiConfig};
      $('lstApiState').textContent=apiConfig.enabled?'已啟用':apiConfig.configured?'已停用，金鑰保留':'尚未產生金鑰';
      $('lstApiAddress').textContent=apiConfig.address||'尚未提供';enableApi();
    }
    function applySettings(kind,next){
      if(kind==='login'){
        const login=next.login||{};
        $('lstAccount').value=safe(next.name??login.account??login.name);
        $('lstDevice').value=safe(next.device??login.device);
        $('lstActualDevice').textContent=safe(next.effectiveDevice??login.actualDevice)||'尚未取得';
        $('lstPassword').value='';$('lstTotp').value='';
        $('lstPassword').placeholder=next.hasPassword||login.hasPassword?'已儲存，留空沿用':'請輸入密碼';
        $('lstTotp').placeholder=next.hasTotp||login.hasTotp?'已儲存，留空沿用':'請輸入 Base32 金鑰或驗證器連結';
        fieldStatus(kind,next.hasTotp||login.hasTotp?'已沿用儲存的登入資料與 TOTP。':'儲存 TOTP 後即可自動完成登入與續約。');
      }else if(kind==='schedule'){
        const schedule=next.schedule;
        $('lstScheduleEnabled').checked=Boolean(schedule&&schedule.enabled!==false);
        $('lstScheduleMode').value=schedule?.mode==='always'?'always':'daily';
        $('lstStart').value=/^\d{2}:\d{2}$/.test(schedule?.start)?schedule.start:'09:00';
        $('lstEnd').value=/^\d{2}:\d{2}$/.test(schedule?.end)?schedule.end:'19:00';
        $('lstAdvance').value=Number.isInteger(schedule?.advance)?String(schedule.advance):'60';
        const days=Array.isArray(schedule?.weekdays)?schedule.weekdays:[1,2,3,4,5];
        for(const input of root.querySelectorAll('[data-lst-weekday]'))input.checked=days.includes(Number(input.dataset.lstWeekday));
        fieldStatus(kind,schedule?'已讀取儲存的續約排程。':'自動續約尚未啟用，本機需求仍可優先開通。');syncSchedule();
      }else renderApi(next.api||next);
    }
    function settingsSummary(kind,next){
      if(kind==='api')return typeof next?.enabled==='boolean'&&typeof next?.configured==='boolean'?
        {code:safe(next?.code),enabled:next.enabled,configured:next.configured,address:safe(next.address)}:null;
      if(next?.code!=='settings')return null;
      if(kind==='login'){
        const login=next.login||{};
        return {code:'settings',name:safe(next.name??login.account??login.name),device:safe(next.device??login.device),
          effectiveDevice:safe(next.effectiveDevice??login.actualDevice),hasPassword:Boolean(next.hasPassword||login.hasPassword),hasTotp:Boolean(next.hasTotp||login.hasTotp)};
      }
      const schedule=next.schedule;
      return {code:'settings',schedule:schedule?{enabled:schedule.enabled!==false,mode:schedule.mode,start:schedule.start,end:schedule.end,
        advance:schedule.advance,weekdays:Array.isArray(schedule.weekdays)?schedule.weekdays.slice(0,7):undefined}:null};
    }
    const hasDraft=kind=>dirty[kind]||kind==='login'&&Boolean($('lstPassword').value||$('lstTotp').value);
    async function loadSettings(kind){
      if(!desktop||disposed||!['login','schedule','api'].includes(kind)||hasDraft(kind))return;
      const serial=loads[kind],editing=revision[kind]||0,cached=settingsCache[kind];
      // Show the last confirmed summary synchronously; only the background read
      // waits for the native page. Secret inputs are never cached.
      if(cached)applySettings(kind,cached);
      else if(kind!=='api')fieldStatus(kind,'正在讀取已儲存設定…');
      let reading=settingsReads[kind];
      if(!reading){
        const command=kind==='api'?'lstApiStatus':kind==='schedule'?'lstGetSchedule':'lstGetSettings';
        reading={serial,promise:Promise.resolve().then(()=>request(command,{},undefined,18000))};
        settingsReads[kind]=reading;
      }
      const current=()=>!disposed&&serial===loads[kind]&&reading.serial===serial&&!hasDraft(kind)&&(revision[kind]||0)===editing;
      try{
        const next=await reading.promise;
        if(!current())return;
        if(kind!=='api'&&next?.code!=='settings'){
          fieldStatus(kind,cached?'暫時無法同步，已保留上次讀取的設定。':codes[next?.code]||'無法讀取設定。');return;
        }
        const summary=settingsSummary(kind,next);
        if(summary){settingsCache[kind]=summary;applySettings(kind,summary);}
        if(kind==='api')$('lstApiMessage').textContent=next?.code&&codes[next.code]?codes[next.code]:'已讀取對外 API 狀態。';
      }catch{if(current()){if(kind==='api')$('lstApiMessage').textContent='無法讀取 API 狀態。';else fieldStatus(kind,cached?'暫時無法同步，已保留上次讀取的設定。':'無法讀取已儲存設定。');}}
      finally{if(settingsReads[kind]===reading)settingsReads[kind]=null;}
    }
    const successful=new Set(['renewed','logged-in','already-logged-in','ready','accepted','frontend-updated','frontend-current','opened','generated','copied','revoked','disabled','missing']);
    async function perform(command,progress,args={},after){
      if(!desktop||busy||disposed)return;
      busy=true;enable();status(progress);
      try{
        const result=await request(command,args,undefined,125000);if(disposed)return;
        if(after)await after(result);
        else status(codes[result?.code]||'操作未完成，請更新狀態確認。',!successful.has(result?.code));
        if(['lstEnsure','lstRenew','lstRefresh','lstReload'].includes(command))await refresh(true);
      }catch{if(!disposed)status('操作未完成，請更新狀態或查看日誌。',true);}
      finally{busy=false;if(!disposed)enable();}
    }
    function saved(kind,result){
      if(result?.code!=='settings'){
        const text=codes[result?.code]||'設定未能儲存，請檢查欄位後重試。';fieldStatus(kind,text);status(text,true);return;
      }
      dirty[kind]=false;loads[kind]++;settingsCache[kind]=settingsSummary(kind,result);applySettings(kind,settingsCache[kind]);
      fieldStatus(kind,kind==='login'?'登入資料已儲存，登入與續約共用這組設定。':'續約設定已儲存。');status(kind==='login'?'登入資料已儲存。':'續約設定已儲存。');
      void refresh(true);
    }
    function renderEvents(){
      renderPagination();const list=$('lstEvents');list.replaceChildren();
      for(const event of events.slice(page*pageSize(),page*pageSize()+pageSize())){
        const item=doc.createElement('li'),stamp=doc.createElement('time'),body=doc.createElement('div'),heading=doc.createElement('strong'),detail=doc.createElement('p');
        stamp.textContent=time(event.utc||event.timestampUtc);
        const kind=safe(event.event||event.kind||event.phase);heading.textContent=eventLabels[kind]||kind||'程式事件';
        const notes=[],reason=safe(event.reason||event.state);if(reason)notes.push(reasons[reason]||eventLabels[reason]||label(reason));
        if(Number.isInteger(event.exitCode))notes.push('退出碼 '+event.exitCode);
        if(Number.isInteger(event.nativeExitCode))notes.push('引擎退出碼 '+event.nativeExitCode);
        if(Number.isInteger(event.nativePid))notes.push('引擎 PID '+event.nativePid);
        if(event.previousHeartbeatUtc)notes.push('上次心跳 '+time(event.previousHeartbeatUtc));
        if(event.uptimeResetObserved===true)notes.push('有系統重新啟動跡象');
        if(event.exceptionType)notes.push(safe(event.exceptionType));
        detail.textContent=notes.join(' · ');body.append(heading,detail);item.append(stamp,body);list.append(item);
      }
      $('lstEventsEmpty').hidden=events.length>0;
    }
    async function loadEvents(){
      if(!desktop||disposed)return;
      try{
        const result=await request('lstEvents',{},undefined,10000);if(disposed)return;
        events=Array.isArray(result?.events)?result.events.slice(0,100):[];page=0;
        $('lstEventsEmpty').textContent=result?.available?'目前沒有啟動退出紀錄。':'尚未建立日誌，之後的啟動與退出會記錄在這裡。';renderEvents();
      }catch{if(!disposed){$('lstEventsEmpty').hidden=false;$('lstEventsEmpty').textContent='無法讀取本機日誌。';}}
    }
    async function select(name){
      if(!pages.includes(name)||disposed)return;
      activePage=name;
      for(const button of root.querySelectorAll('[data-lst-page]'))button.setAttribute('aria-pressed',String(button.dataset.lstPage===name));
      for(const panel of root.querySelectorAll('[data-lst-panel]'))panel.hidden=panel.dataset.lstPanel!==name;
      if(!active())return;
      if(name==='events')await loadEvents();else if(['login','schedule','api'].includes(name))await loadSettings(name);
    }
    for(const kind of ['login','schedule']){
      const form=$(kind==='login'?'lstLoginForm':'lstScheduleForm');
      const edited=()=>{dirty[kind]=true;revision[kind]++;loads[kind]++;fieldStatus(kind,'目前有尚未儲存的變更。');if(kind==='schedule')syncSchedule();};
      on(form,'input',edited);on(form,'change',edited);
    }
    on($('lstLoginForm'),'submit',event=>{
      event.preventDefault();
      const args={account:$('lstAccount').value.trim(),password:$('lstPassword').value,totp:$('lstTotp').value.trim(),device:$('lstDevice').value.trim().toUpperCase()};
      if(!args.account||args.device&&!/^[0-9A-F]{32}$/.test(args.device)){fieldStatus('login','請填寫帳號與有效的 32 位裝置 ID，裝置 ID 也可留空。');return;}
      void perform('lstSaveLogin','正在儲存登入設定…',args,result=>saved('login',result));
    });
    on($('lstScheduleForm'),'submit',event=>{
      event.preventDefault();
      const args={enabled:$('lstScheduleEnabled').checked,mode:$('lstScheduleMode').value,start:$('lstStart').value,end:$('lstEnd').value,
        advance:Number($('lstAdvance').value),weekdays:[...root.querySelectorAll('[data-lst-weekday]')].filter(x=>x.checked).map(x=>Number(x.dataset.lstWeekday))};
      if(!Number.isInteger(args.advance)||args.advance<1||args.advance>60||!['always','daily'].includes(args.mode)||
          !/^([01]\d|2[0-3]):[0-5]\d$/.test(args.start)||!/^([01]\d|2[0-3]):[0-5]\d$/.test(args.end)||args.mode==='daily'&&args.start===args.end){fieldStatus('schedule','請確認時間範圍與 1～60 分鐘的提前上限。');return;}
      void perform('lstSaveSchedule','正在儲存續約設定…',args,result=>saved('schedule',result));
    });
    on($('lstRefreshState'),'click',()=>refresh());
    for(const [id,command,progress] of [['lstEnsure','lstEnsure','正在優先開通，必要時會自動登入並續約…'],['lstRenew','lstRenew','正在送出續約認證…'],['lstRefresh','lstRefresh','正在熱更新畫面…'],['lstReload','lstReload','正在切換功能模組…'],['lstOpenLogs','lstOpenLogs','正在開啟日誌資料夾…']])on($(id),'click',()=>perform(command,progress));
    for(const [id,command,progress] of [['lstApiGenerate','lstApiGenerate','正在產生或啟用 API 金鑰…'],['lstApiCopy','lstApiCopy','正在複製 API 金鑰…'],['lstApiConfirmRevoke','lstApiRevoke','正在撤銷 API 金鑰…']])on($(id),'click',()=>{
      confirming=false;enableApi();
      void perform(command,progress,{},result=>{loads.api++;renderApi(result);const text=codes[result?.code]||'API 操作未完成。';$('lstApiMessage').textContent=text;status(text,!successful.has(result?.code));});
    });
    on($('lstApiRevoke'),'click',()=>{confirming=true;enableApi();});
    on($('lstApiCancelRevoke'),'click',()=>{confirming=false;enableApi();});
    on($('lstLoadEvents'),'click',loadEvents);
    on($('lstEventsPrevious'),'click',()=>{if(page>0){page--;renderEvents();}});
    on($('lstEventsNext'),'click',()=>{if((page+1)*pageSize()<events.length){page++;renderEvents();}});
    for(const button of root.querySelectorAll('[data-lst-page]'))on(button,'click',()=>{void select(button.dataset.lstPage);});
    on(doc.querySelector('[data-category=lst]'),'click',()=>{void refresh();if(activePage==='events')void loadEvents();else if(['login','schedule','api'].includes(activePage))void loadSettings(activePage);});
    on(doc,'visibilitychange',()=>{if(active())void refresh(true);});
    const api={refresh,select,loadSettings,dispose(){if(disposed)return;disposed=true;clearInterval(timer);for(const cleanup of cleanups)cleanup();instances.delete(doc);mounted.delete(api);}};
    instances.set(doc,api);mounted.add(api);on(globalThis,'pagehide',()=>api.dispose());
    enable();if(!desktop)status('請使用 Windows 版美工小工具管理雷神塔。');
    else{timer=setInterval(()=>{if(active()&&!busy)void refresh(true);},15000);if(active())void refresh();}
    globalThis.CampStudioHot?.mounted('lst');return api;
  }
  globalThis.CampLst={init,disposeAll(){for(const api of [...mounted])api.dispose();}};
})();
