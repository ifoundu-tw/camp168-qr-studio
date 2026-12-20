(function () {
  'use strict';

  const $ = id => document.getElementById(id);
  const delay = 500;

  function init(desktop,request,addDrop) {
    const cards = new Map();
    const activeButtons = new WeakSet();
    let snapshot = {enabled:false,groups:[],notice:''};
    let ready = false;
    let queue = Promise.resolve();
    let refreshTimer;
    const status = (text,error=false) => {
      $('desktopStatus').textContent = text;
      $('desktopStatus').classList.toggle('error',error);
    };
    const isActive = () => !$('desktopTool').hidden;

    if (!desktop) {
      for (const button of $('desktopTool').querySelectorAll('button')) button.disabled = true;
      status('請使用 Windows 版 EXE 管理桌面分類和便籤。');
      globalThis.CampStudioHot?.mounted('desktop');
      return;
    }

    function serialize(task) {
      const pending = queue.then(task);
      queue = pending.catch(()=>{});
      return pending;
    }

    function command(action,args={},files) {
      return serialize(async()=>{
        const next = await request(action,args,files);
        if (next && Array.isArray(next.groups)) render(next);
        return next;
      });
    }

    async function action(button,operation) {
      activeButtons.add(button);
      button.disabled = true;
      try {
        await operation();
      } catch (error) {
        status(error.message || '無法完成桌面操作。',true);
      } finally {
        activeButtons.delete(button);
        button.disabled = button.id === 'desktopLock' &&
          (!snapshot.enabled || !snapshot.native?.running || Boolean(snapshot.native?.pending));
      }
    }

    function noteStatus(view,text,error=false) {
      view.saveStatus.textContent = text;
      view.saveStatus.classList.toggle('error',error);
    }

    async function saveNote(view) {
      clearTimeout(view.noteTimer);
      view.noteTimer = null;
      if (!view.noteDirty || !cards.has(view.id)) return;
      const text = view.note.value;
      const revision = view.noteRevision;
      noteStatus(view,'正在儲存…');
      try {
        await command('desktopUpdate',{group:view.id,text});
        if (view.noteRevision === revision) {
          view.noteDirty = false;
          noteStatus(view,'已儲存');
        }
      } catch (error) {
        noteStatus(view,error.message || '儲存失敗，請稍後重試。',true);
      }
    }

    function addButton(parent,text,callback,className='') {
      const button = document.createElement('button');
      button.type = 'button';
      button.textContent = text;
      button.className = className;
      button.addEventListener('click',()=>action(button,callback));
      parent.append(button);
      return button;
    }

    function createCard(group) {
      const article = document.createElement('article');
      article.className = 'panel desktop-card';
      const heading = document.createElement('div');
      heading.className = 'desktop-card-head';
      const title = document.createElement('h2');
      const actions = document.createElement('div');
      actions.className = 'desktop-card-actions';
      heading.append(title,actions);
      const view = {
        id:group.id,article,title,kind:group.kind,titleDirty:false,titleRevision:0,
        noteDirty:false,noteRevision:0,noteTimer:null,items:new Map()
      };
      const native = group.kind === 'native';
      article.classList.toggle('desktop-native-card',native);
      const badge = document.createElement('span');
      badge.className = 'desktop-kind';
      badge.textContent = native ? '原生桌面框' : group.kind === 'note' ? '便籤' : '舊檔案清單';
      article.append(badge);
      if (group.kind === 'note') {
        view.pinned = Boolean(group.pinned);
        view.pin = addButton(actions,'📌 置頂',()=>command('desktopPin',{
          group:view.id,pinned:!view.pinned
        }),'desktop-pin');
        view.pin.setAttribute('aria-label','將這張便籤置頂');
      }
      view.collapse = addButton(actions,'收合',()=>command('desktopCollapse',{group:view.id}));
      view.collapse.hidden = native;
      addButton(actions,'移除',async()=>{
        const label = view.kind === 'note' ? '刪除「'+view.title.textContent+'」便籤及其內容？' :
          '移除「'+view.title.textContent+'」分類框？';
        if (!confirm(label)) return;
        clearTimeout(view.noteTimer);
        await command('desktopRemove',{group:view.id});
      },'plain');
      const fields = document.createElement('div');
      fields.className = 'desktop-card-fields';
      const nameLabel = document.createElement('label');
      nameLabel.textContent = group.kind === 'note' ? '便籤名稱' : '分類名稱';
      const nameInput = document.createElement('input');
      nameInput.type = 'text';
      nameInput.maxLength = 60;
      nameInput.setAttribute('aria-label',nameLabel.textContent);
      nameLabel.append(nameInput);
      view.nameInput = nameInput;
      nameInput.addEventListener('input',()=>{
        view.titleDirty = true;
        view.titleRevision++;
      });
      nameInput.addEventListener('change',async()=>{
        if (!view.titleDirty) return;
        const next = nameInput.value.trim();
        if (!next) {
          status('請輸入分類或便籤名稱。',true);
          return;
        }
        const revision = view.titleRevision;
        try {
          await command('desktopUpdate',{group:view.id,title:next});
          if (view.titleRevision === revision) {
            view.titleDirty = false;
            view.title.textContent = next;
          }
        } catch (error) { status(error.message,true); }
      });
      nameInput.addEventListener('keydown',event=>{
        if (event.key === 'Enter') nameInput.blur();
      });
      const colorLabel = document.createElement('label');
      colorLabel.textContent = '顏色';
      const colorInput = document.createElement('input');
      colorInput.type = 'color';
      colorInput.setAttribute('aria-label','分類或便籤顏色');
      colorInput.addEventListener('change',async()=>{
        article.style.setProperty('--desktop-color',colorInput.value);
        try { await command('desktopUpdate',{group:view.id,color:colorInput.value}); }
        catch (error) { status(error.message,true); }
      });
      colorLabel.append(colorInput);
      view.colorInput = colorInput;
      fields.append(nameLabel,colorLabel);
      const opacityRow = document.createElement('div');
      opacityRow.className = 'desktop-opacity';
      const opacityLabel = document.createElement('label');
      const opacityId = 'desktopOpacity-'+group.id;
      opacityLabel.htmlFor = opacityId;
      opacityLabel.textContent = group.kind === 'note' || native ? '背景不透明度' : '不透明度';
      const opacity = document.createElement('input');
      opacity.type = 'range';
      opacity.id = opacityId;
      opacity.min = group.kind === 'note' || native ? '10' : '50';
      opacity.max = '100';
      opacity.step = '5';
      const opacityValue = document.createElement('output');
      opacityValue.htmlFor = opacityId;
      opacity.addEventListener('input',()=>{ opacityValue.value = opacity.value+'%'; });
      opacity.addEventListener('change',async()=>{
        try { await command('desktopUpdate',{group:view.id,opacity:Number(opacity.value)/100}); }
        catch (error) { status(error.message,true); }
      });
      opacityRow.append(opacityLabel,opacity,opacityValue);
      view.opacity = opacity;
      view.opacityValue = opacityValue;
      article.append(heading,fields,opacityRow);

      if (native) {
        const hint = document.createElement('p');
        hint.className = 'desktop-opacity-hint';
        hint.textContent = '只調整分類框背景，標題與圖示維持不透明。圖示區左右預留 25px，右側包含捲軸。';
        article.append(hint);
      }

      if (group.kind === 'note') {
        const opacityHint = document.createElement('p');
        opacityHint.className = 'desktop-opacity-hint';
        opacityHint.textContent = '只調整便籤背景，文字維持不透明。';
        article.append(opacityHint);
        const label = document.createElement('label');
        label.className = 'desktop-note-label';
        label.textContent = '便籤內容';
        const note = document.createElement('textarea');
        note.className = 'desktop-note';
        note.maxLength = 100000;
        note.placeholder = '在這裡寫下待辦或備忘…';
        note.setAttribute('aria-label','便籤內容');
        label.append(note);
        const saveStatus = document.createElement('p');
        saveStatus.className = 'desktop-note-status';
        saveStatus.setAttribute('role','status');
        view.note = note;
        view.saveStatus = saveStatus;
        note.addEventListener('input',()=>{
          view.noteDirty = true;
          view.noteRevision++;
          noteStatus(view,'等待儲存…');
          clearTimeout(view.noteTimer);
          view.noteTimer = setTimeout(()=>saveNote(view),delay);
        });
        note.addEventListener('blur',()=>saveNote(view));
        article.append(label,saveStatus);
      } else if (native) {
        const hint = document.createElement('p');
        hint.className = 'desktop-native-hint';
        hint.textContent = '把桌面圖示拖入分類框即可加入，拖出即可移除。拖標題時圖示會一起移動。';
        const count = document.createElement('p');
        count.className = 'desktop-count';
        const list = document.createElement('ul');
        list.className = 'desktop-items desktop-native-items';
        list.setAttribute('aria-label','原生桌面框內的圖示');
        view.count = count;
        view.list = list;
        article.append(hint,count,list);
      } else {
        const drop = document.createElement('div');
        drop.className = 'desktop-drop';
        const hint = document.createElement('p');
        hint.textContent = '拖入檔案、資料夾或捷徑即可加入這個分類。';
        const addActions = document.createElement('div');
        addActions.className = 'desktop-card-actions';
        addButton(addActions,'加入檔案',()=>command('desktopPick',{group:view.id}));
        addButton(addActions,'加入資料夾',()=>command('desktopFolder',{group:view.id}));
        drop.append(hint,addActions);
        addDrop(drop,async files=>{
          try { await command('desktopDrop',{group:view.id},files); }
          catch (error) { status(error.message,true); }
        });
        const count = document.createElement('p');
        count.className = 'desktop-count';
        const list = document.createElement('ul');
        list.className = 'desktop-items';
        list.setAttribute('aria-label','分類內容');
        view.count = count;
        view.list = list;
        article.append(drop,count,list);
      }
      return view;
    }

    function renderItems(view,items) {
      const present = new Set(items.map(item=>item.path));
      for (const [path,row] of view.items) {
        if (present.has(path)) continue;
        row.element.remove();
        view.items.delete(path);
      }
      for (const item of items) {
        let row = view.items.get(item.path);
        if (!row) {
          const element = document.createElement('li');
          const open = addButton(element,item.name,()=>command('desktopOpen',{group:view.id,path:item.path}),'desktop-item-open');
          const unlink = addButton(element,'移除',()=>command('desktopUnlink',{group:view.id,path:item.path}),'plain desktop-item-remove');
          row = {element,open,unlink};
          view.items.set(item.path,row);
          view.list.append(element);
        }
        row.open.textContent = item.name+(item.exists === false ? '（找不到來源）' : '');
        row.open.title = item.path;
        row.open.dataset.missing = item.exists === false;
        row.open.disabled = item.exists === false;
        row.unlink.setAttribute('aria-label','移除 '+item.name);
      }
      view.count.textContent = items.length+' 個項目';
    }

    function renderNativeItems(view,items) {
      const present = new Set(items.map((item,index)=>item.id || item.name+'-'+index));
      for (const [id,row] of view.items) {
        if (present.has(id)) continue;
        row.element.remove();
        view.items.delete(id);
      }
      items.forEach((item,index)=>{
        const id = item.id || item.name+'-'+index;
        let row = view.items.get(id);
        if (!row) {
          const element = document.createElement('li');
          row = {element};
          view.items.set(id,row);
          view.list.append(element);
        }
        row.element.textContent = item.name || '桌面圖示';
      });
      view.count.textContent = items.length+' 個桌面圖示';
    }

    function render(next) {
      snapshot = next;
      ready = true;
      $('desktopToggle').textContent = next.enabled ? '隱藏桌面框' : '啟用桌面分類';
      $('desktopToggle').setAttribute('aria-pressed',String(next.enabled));
      const nativeCore = next.native || {};
      const layoutLocked = Boolean(nativeCore.layoutLocked);
      $('desktopLock').textContent = layoutLocked ? '🔓 解鎖框架' : '🔒 鎖定框架';
      $('desktopLock').setAttribute('aria-pressed',String(layoutLocked));
      $('desktopLock').disabled = activeButtons.has($('desktopLock')) ||
        !next.enabled || !nativeCore.running || Boolean(nativeCore.pending);
      $('desktopLock').title = !next.enabled ? '先啟用桌面分類' :
        layoutLocked ? '允許調整所有分類框的位置與大小' : '鎖定所有分類框的位置與大小';
      $('desktopLockStatus').textContent = layoutLocked ?
        '所有分類框的位置與大小已鎖定。內容超出時可上下捲動，檔案仍可拖入、拖出及依插入線排序。' :
        '框架大小由你調整，內容超出時在框內上下捲動。按「鎖定框架」可一次鎖住所有分類框。';
      $('desktopLockStatus').classList.toggle('locked',layoutLocked);
      $('desktopNativeStatus').textContent = nativeCore.notice || (nativeCore.running ?
        '原生核心已啟用：在桌面空白處按住右鍵拖曳，即可畫出新分類框。' :
        '啟用桌面分類後，可在桌面空白處按住右鍵拖曳建立原生框。');
      $('desktopNativeStatus').classList.toggle('error',nativeCore.state === 'error' || Boolean(nativeCore.pending));
      $('desktopEmpty').hidden = Boolean(next.groups.length);
      const present = new Set(next.groups.map(group=>group.id));
      for (const [id,view] of cards) {
        if (present.has(id)) continue;
        clearTimeout(view.noteTimer);
        view.article.remove();
        cards.delete(id);
      }
      for (const group of next.groups) {
        let view = cards.get(group.id);
        if (!view) {
          view = createCard(group);
          cards.set(group.id,view);
          $('desktopGroups').append(view.article);
        }
        view.title.textContent = group.title;
        view.collapse.textContent = group.collapsed ? '展開' : '收合';
        view.collapse.setAttribute('aria-expanded',String(!group.collapsed));
        view.article.style.setProperty('--desktop-color',group.color || '#253b63');
        if (!view.titleDirty && document.activeElement !== view.nameInput) view.nameInput.value = group.title;
        if (document.activeElement !== view.colorInput) view.colorInput.value = group.color || '#253b63';
        if (document.activeElement !== view.opacity) {
          view.opacity.value = Math.round((group.opacity || 1)*100);
          view.opacityValue.value = view.opacity.value+'%';
        }
        if (group.kind === 'note') {
          view.pinned = Boolean(group.pinned);
          view.pin.textContent = view.pinned ? '📌 已置頂' : '📌 置頂';
          view.pin.setAttribute('aria-pressed',String(view.pinned));
          view.pin.setAttribute('aria-label',view.pinned ? '取消這張便籤的置頂' : '將這張便籤置頂');
          view.pin.title = view.pinned ? '目前顯示在其他視窗上方，點一下取消' : '讓這張便籤顯示在其他視窗上方';
          view.article.classList.toggle('desktop-pinned',view.pinned);
          if (!view.noteDirty && document.activeElement !== view.note) {
            view.note.value = group.text || '';
            noteStatus(view,'自動儲存在這台電腦');
          }
        } else if (group.kind === 'native') {
          renderNativeItems(view,group.items || []);
        } else {
          renderItems(view,group.items || []);
        }
      }
      status(next.notice || (next.enabled ? (layoutLocked ? '框架已鎖定；拖動檔案時，插入線會顯示預計放入的位置。' :
        '桌面分類已啟用。拖標題移動、拖邊緣調整大小；拖動檔案依插入線排序。') :
        '桌面框已隱藏。點「啟用桌面分類」即可繼續使用。'));
    }

    async function refresh() {
      if (!isActive()) return;
      try { await command('desktopState'); }
      catch (error) { status(error.message || '無法讀取桌面設定。',true); }
    }

    const create = async kind=>{
      const name = $('desktopName').value.trim();
      const title = name || (kind === 'note' ? '新便籤' : '新分類');
      await command('desktopCreate',{title,kind});
      $('desktopName').value = '';
    };
    $('desktopCreate').addEventListener('click',()=>action($('desktopCreate'),()=>create('files')));
    $('desktopNote').addEventListener('click',()=>action($('desktopNote'),()=>create('note')));
    $('desktopName').addEventListener('keydown',event=>{
      if (event.key === 'Enter') $('desktopCreate').click();
    });
    $('desktopToggle').addEventListener('click',()=>action($('desktopToggle'),()=>
      command('desktopShow',{enabled:!snapshot.enabled})));
    $('desktopArrange').addEventListener('click',()=>action($('desktopArrange'),()=>command('desktopArrange')));
    $('desktopAuto').addEventListener('click',()=>action($('desktopAuto'),()=>command('desktopAuto')));
    $('desktopLock').addEventListener('click',()=>action($('desktopLock'),()=>command('desktopLock',{
      locked:!Boolean(snapshot.native?.layoutLocked)
    })));
    $('desktopRefresh').addEventListener('click',()=>action($('desktopRefresh'),refresh));
    document.querySelector('[data-category=desktop]').addEventListener('click',()=>{
      if (!ready) status('正在讀取桌面分類…');
      refresh();
    });
    desktop.addEventListener('message',({data})=>{
      if (data.event !== 'desktopChanged' || !isActive()) return;
      clearTimeout(refreshTimer);
      refreshTimer = setTimeout(refresh,80);
    });
    globalThis.addEventListener('focus',()=>{ if (ready) refresh(); });
    globalThis.CampStudioHot?.mounted('desktop');
  }

  globalThis.CampDesktop = {init};
})();
