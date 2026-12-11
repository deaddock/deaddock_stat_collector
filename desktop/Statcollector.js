(() => {
  const bridge = window.chrome.webview;
  const root = document.getElementById('dd-statcollector-preview');
  const $ = (selector) => root.querySelector(selector);
  const send = (message) => bridge.postMessage(message);
  const guide = $('#dd-manual');
  const tabs = [...guide.querySelectorAll('[role="tab"]')];
  const tabList = $('[role="tablist"]');
  const guideButton = $('[data-action="manual"]');
  const previous = $('[data-guide-prev]');
  const next = $('[data-guide-next]');
  const firstOnly = $('[data-first-only]');
  const optOut = $('[data-guide-opt-out]');
  const accountDialog = $('#dd-account-dialog');
  const accountInput = $('#dd-account-input');
  const accountError = $('[data-account-error]');
  const recordsButton = $('[data-action="records"]');
  const matchesBody = $('[data-matches]');
  const results = {
    Registered: ['이미 등록됨', 'dd-skipped'],
    Sent: ['✓ 전송 완료', 'dd-done'],
    NeedReference: ['경기 참조 대기', 'pending'],
    Waiting: ['등록 확인 대기', 'pending'],
    Failed: ['전송 실패', 'dd-error']
  };
  let currentTab = 0;
  let guideRestored = false;
  let backdropPressed = false;
  let currentState;
  let lastSources;
  const filter = $('[data-filter]');
  const icons = {
    '[data-group=pending] span':'clock', '[data-group=Registered] span':'db',
    '[data-group=Sent] span':'check', '[data-group=Failed] span':'alert',
    '[data-dialog=api-dialog], #api-title':'api', '[data-dialog=paths-dialog], #paths-title':'folder',
    '[data-dialog=live-dialog], #live-title':'live', '#dd-account-title':'user'
  };
  for (const [selector, icon] of Object.entries(icons)) {
    for (const node of root.querySelectorAll(selector)) {
      node.insertAdjacentHTML('afterbegin', '<svg class="ui-icon" aria-hidden="true"><use href="#ic-'+icon+'"/></svg>');
    }
  }
  $('[data-live]').addEventListener('change', event => send(event.target.checked ? 'live:on' : 'live:off'));
  filter.addEventListener('change', () => { if (currentState) renderMatches(currentState); });

  function showSources(sources) {
    const key = JSON.stringify(sources);
    if (lastSources === key) return;
    lastSources = key;
    const container = $('[data-game-sources]');
    container.replaceChildren();
    if (!sources.length) container.textContent = 'Deadlock 설치 경로를 확인할 수 없습니다.';
    sources.forEach((source, index) => {
      for (const [title, name, exists] of [['리플레이', 'replays', source.replays], ['게임 로그', 'console.log', source.log]]) {
        const row = container.appendChild(document.createElement('div'));
        row.className = 'dd-source-row';
        const label = row.appendChild(document.createElement('div'));
        label.textContent = title + (exists ? ' · 경로 확인됨' : ' · 파일 대기');
        label.appendChild(document.createElement('code')).textContent = source.path + '\\' + name;
        if (name === 'replays' && exists) {
          const open = row.appendChild(document.createElement('button'));
          open.className = 'dd-link';
          open.textContent = '폴더 열기';
          open.onclick = () => send('replays:' + index);
        }
      }
    });
  }

  function selectTab(index, focus = false) {
    currentTab = index;
    tabs.forEach((tab, position) => {
      const selected = position === index;
      tab.setAttribute('aria-selected', String(selected));
      tab.tabIndex = selected ? 0 : -1;
      document.getElementById(tab.getAttribute('aria-controls')).hidden = !selected;
    });
    tabList.style.setProperty('--tab', index);
    $('.dd-guide-body').scrollTop = 0;
    $('[data-guide-page]').textContent = (index + 1) + ' / ' + tabs.length;
    previous.hidden = index === 0;
    next.textContent = index === tabs.length - 1 ? '확인' : '다음';
    if (focus) tabs[index].focus();
  }

  function openGuide(index, firstRun = false) {
    if (guide.open || accountDialog.open) return;
    firstOnly.hidden = !firstRun;
    selectTab(index);
    guide.showModal();
    tabs[index].focus();
  }

  function closeGuide() {
    if (!guide.open) return;
    send('guide:' + currentTab + ':' + Number(optOut.checked));
    guide.close();
    guideButton.focus();
  }

  guideButton.addEventListener('click', () => openGuide(currentTab));
  $('[data-action="api-help"]').addEventListener('click', () => { document.getElementById('api-dialog').close(); openGuide(tabs.length - 1); });
  tabs.forEach((tab, index) => tab.addEventListener('click', () => selectTab(index)));
  tabList.addEventListener('keydown', (event) => {
    const targets = { ArrowRight: (currentTab + 1) % tabs.length, ArrowLeft: (currentTab + tabs.length - 1) % tabs.length, Home: 0, End: tabs.length - 1 };
    if (!Object.hasOwn(targets, event.key)) return;
    event.preventDefault();
    selectTab(targets[event.key], true);
  });
  previous.addEventListener('click', () => { if (currentTab > 0) selectTab(currentTab - 1, true); });
  next.addEventListener('click', () => { if (currentTab === tabs.length - 1) closeGuide(); else selectTab(currentTab + 1); });
  guide.querySelectorAll('[data-guide-close]').forEach((button) => button.addEventListener('click', closeGuide));
  guide.addEventListener('cancel', (event) => { event.preventDefault(); closeGuide(); });
  guide.addEventListener('pointerdown', (event) => { backdropPressed = event.target === guide; });
  guide.addEventListener('click', (event) => {
    if (backdropPressed && event.target === guide) closeGuide();
    backdropPressed = false;
  });

  let releaseState = 'checking', waitingForRelease = false;
  function showReleaseResult() {
    if (releaseState === 'available') send('release-download');
    else if (releaseState === 'current') toast('최신 버전입니다.');
    else if (releaseState === 'unknown') toast('최신 버전을 확인할 수 없습니다.');
    else { waitingForRelease = true; toast('최신 버전을 확인하는 중입니다.'); }
  }
  $('[data-action="release-download"]').addEventListener('click', () => {
    if (waitingForRelease) return;
    releaseState = 'checking';
    waitingForRelease = true;
    send('release-check');
  });
  for (const action of ['toggle', 'scan', 'folder', 'choose-folder', 'auto-folder', 'launch-game', 'records', 'health','more-history'])
    $('[data-action="' + action + '"]').addEventListener('click', () => send(action));
  $('[data-account-form]').addEventListener('submit', (event) => {
    event.preventDefault();
    accountError.textContent = '';
    send('records:' + accountInput.value);
  });
  $('[data-account-close]').addEventListener('click', () => accountDialog.close());
  accountDialog.addEventListener('close', () => { accountInput.value = ''; recordsButton.focus(); });

  let sort = 'game', descending = true, detailId = null, toastTimer;
  const rowNodes = new Map();
  const visibleMatches = new Map();
  const dialog = $('#match-dialog');
  const actionable = result => ['Waiting','NeedReference','Failed'].includes(result);
  function toast(message) {
    clearTimeout(toastTimer);
    $('[data-notice]').textContent = message;
    toastTimer = setTimeout(() => { $('[data-notice]').textContent = ''; }, 3500);
  }
  function stamp(seconds, full = false) {
    if (!seconds) return '—';
    const d = new Date(seconds * 1000), pad = n => String(n).padStart(2,'0');
    return (full ? d.getFullYear()+'.' : '') + pad(d.getMonth()+1)+'.'+pad(d.getDate())+' '+
      pad(d.getHours())+':'+pad(d.getMinutes())+(full ? ':'+pad(d.getSeconds()) : '');
  }
  const heroFor = item => portraits[item.hero];
  function siteColor(status) {
    if (status === '반영됨') return 'site-published';
    if (status === '미반영' || status === '목록 미반영') return 'site-missing';
    return 'site-unknown';
  }
  function portrait(item) {
    const hero = heroFor(item);
    const placeholder = document.createElement('span');
    placeholder.className = 'portrait '+(currentState?.busy && !item.siteState ? 'skeleton' : 'silhouette'); placeholder.title = '영웅 미확인'; placeholder.setAttribute('aria-label',placeholder.title);
    if (!hero) return placeholder;
    const img = document.createElement('img');
    img.className='portrait'; img.alt=hero.name; img.title=hero.name+' · 플레이한 영웅'; img.src=hero.image;
    img.onerror=()=>img.replaceWith(placeholder);
    return img;
  }
  function addText(parent,tag,value,cls) {
    const node=document.createElement(tag);
    if (cls) node.className=cls;
    node.textContent=value; parent.appendChild(node); return node;
  }
  function detail(item,disabled) {
    $('[data-detail-title]').textContent='경기 #'+item.id;
    const list=$('[data-details]'); list.replaceChildren();
    addText(list,'dt','영웅');
    const face=document.createElement('dd');face.append(portrait(item),' '+(heroFor(item)?.name || '미확인'));list.append(face);
    const reason = {Waiting:item.siteState==='확인 보류'?'사이트 전적 응답 확인 보류':'등록 또는 응답 확인 대기', NeedReference:'전송에 필요한 조회 키 대기', Failed:'전송 요청 실패'};
    for (const [label,value] of Object.entries({'게임 모드':item.mode || '모드 미확인','승패':item.outcome || '승패 미확인','처리 상태':(item.checkingEnd ? '등록 확인 중' : results[item.result][0]),'Deadlock API':item.apiState || '미확인',
      '내 전적 목록':item.siteState || '미확인','목록 반영 확인 시각':stamp(item.siteChecked,true),'경기 상세':item.detailState==='반영됨'?'조회 가능':item.detailState || '미확인','게임 시작':stamp(item.game,true),'전송 완료':stamp(item.sent,true),
      '발견 경로':item.source || '미확인','최초 발견':stamp(item.discovered,true),'조회 키':item.reference == null?'미확인':item.reference?'확보':'대기',
      '마지막 전송 시도':stamp(item.attempt,true),'다음 단계':currentState?.savedView?'Steam에 로그인하면 최신 상태를 확인합니다.':!item.reference && actionable(item.result)?'Deadlock에서 모든 매치 기록 보기를 열고 해당 경기가 있는 페이지로 이동한 뒤 지금 확인을 누르세요.':'마지막 확인 결과를 표시하고 있습니다.','처리 사유':item.siteState==='반영됨' && item.apiState==='미등록'?'사이트 반영 확인 · 전송 생략':reason[item.result] || '처리 완료'})){
      addText(list,'dt',label);addText(list,'dd',value,label==='내 전적 목록' ? siteColor(value) : '');
    }
    $('[data-detail-retry]').hidden=!actionable(item.result);
    $('[data-detail-retry]').disabled=disabled || !!currentState?.savedView;
  }
  $('[data-detail-retry]').onclick=()=>send('retry:'+detailId);
  dialog.addEventListener('close',()=>{
    const row=rowNodes.get(detailId);
    row?.classList.remove('selected');
    if (!root.querySelector('dialog[open]') && document.activeElement === document.body)
      row?.querySelector('button')?.focus({preventScroll:true});
    detailId=null;
  });
  function showMatch(id) {
    detailId=id;const item=currentState.matches.find(x=>x.id===id);
    if (!item) return;
    rowNodes.get(id)?.classList.add('selected');
    detail(item,currentState.busy || currentState.paused || currentState.waiting || currentState.apiStatus!=='연결 정상');
    dialog.showModal();
  }
  for (const button of root.querySelectorAll('[data-dialog]')) {
    const popup=document.getElementById(button.dataset.dialog);
    button.onclick=()=>popup.showModal();
    popup.addEventListener('close',()=>{
      if (!root.querySelector('dialog[open]')) button.focus({preventScroll:true});
    });
  }
  for (const button of root.querySelectorAll('[data-close]')) button.onclick=()=>button.closest('dialog').close();
  for (const popup of root.querySelectorAll('.popup')) popup.addEventListener('click', event=>{
    const r=popup.getBoundingClientRect();
    if(event.target===popup && (event.clientX<r.left || event.clientX>r.right || event.clientY<r.top || event.clientY>r.bottom)) popup.close();
  });
  for (const button of root.querySelectorAll('[data-group]')) button.onclick=()=>{
    filter.value=filter.value===button.dataset.group?'all':button.dataset.group;
    if(currentState)renderMatches(currentState);
  };
  for(const button of root.querySelectorAll('[data-sort]')) button.onclick=()=>{
    descending=button.dataset.clicked==='yes' && sort===button.dataset.sort ? !descending : true;
    sort=button.dataset.sort;button.dataset.clicked='yes';if(currentState)renderMatches(currentState);
  };
  function renderMatches(state) {
    const disabled=state.paused || state.busy || state.waiting || state.apiStatus!=='연결 정상';
    const group=item=>['Waiting','NeedReference'].includes(item.result)?'pending':item.result;
    for(const card of root.querySelectorAll('[data-group]')){
      const count=state.matches.filter(item=>group(item)===card.dataset.group).length;
      card.querySelector('b').textContent=count;
      card.style.setProperty('--share',(state.matches.length ? count/state.matches.length*100 : 0)+'%');
      card.setAttribute('aria-pressed',String(filter.value===card.dataset.group));
    }
    for(const btn of root.querySelectorAll('[data-sort]')){
      const active=sort===btn.dataset.sort;
      btn.parentElement.setAttribute('aria-sort',active?(descending?'descending':'ascending'):'none');
      btn.textContent=(btn.dataset.sort==='game'?'게임 시각':'전송 시각')+(active?(descending?' ↓':' ↑'):'');
    }
    const rows=state.matches.filter(x=>filter.value==='all'||group(x)===filter.value).sort((a,b)=>{
      if (sort === "game" && descending && !!a.justEnded !== !!b.justEnded) return a.justEnded ? -1 : 1;
      if(!!a[sort]!==!!b[sort])return a[sort]?-1:1;
      return ((a[sort]||0)-(b[sort]||0))*(descending?-1:1)||(b.detected||0)-(a.detected||0);
    });
    $('[data-count]').textContent=rows.length+'건';
    const ids=new Set(rows.map(item=>item.id));
    for(const [id,node] of rowNodes)if(!ids.has(id)){node.remove();rowNodes.delete(id);}
    if(!rows.length){
      if(!matchesBody.querySelector('.empty')){const cell=matchesBody.insertRow().insertCell();cell.colSpan=6;cell.className='empty';}
      matchesBody.querySelector('.empty').textContent=filter.value==='all'?'표시할 경기 기록이 없습니다.':'이 상태의 최근 경기가 없습니다.';
    }else matchesBody.querySelector('.empty')?.parentElement.remove();
    rows.forEach((item,index)=>{
      let row=rowNodes.get(item.id);
      if(!row){row=document.createElement('tr');row.dataset.id=item.id;row.onclick=()=>showMatch(item.id);rowNodes.set(item.id,row);}
      if(matchesBody.children[index]!==row)matchesBody.insertBefore(row,matchesBody.children[index]||null);
      const key=JSON.stringify(item);
      if(row.dataset.key!==key){
        row.dataset.outcome=item.outcome==='승리'?'win':item.outcome==='패배'?'loss':'';
        row.dataset.key=key;row.replaceChildren();row.insertCell().append(portrait(item));
        const open=addText(row.insertCell(),'button','#'+item.id,'match-open');
        open.setAttribute('aria-label','경기 '+item.id+' 상세');
        const metrics=row.insertCell();
        addText(metrics,'span',item.mode || '모드 미확인');
        addText(metrics,'div',item.outcome || '승패 미확인',item.outcome==='승리'?'site-published':item.outcome==='패배'?'site-missing':'');
        row.insertCell().textContent=stamp(item.game);
        const sent=row.insertCell();sent.textContent=stamp(item.sent);if(item.sent)sent.className='submitted';
        const cell=row.insertCell();addText(cell,'span',(item.checkingEnd ? '등록 확인 중' : results[item.result][0]),results[item.result][1]);
        const checks=addText(cell,'small','API '+(item.apiState||'미확인')+' / ');
        addText(checks,'span','사이트 '+(item.siteState||'미확인'),siteColor(item.siteState));
      }
    });
    if(dialog.open){const item=state.matches.find(x=>x.id===detailId);if(item)detail(item,disabled);else dialog.close();}
  }
  bridge.addEventListener('message', ({ data }) => {
    if (data.type === 'installed') {
      $('[data-installed]').textContent = data.tag;
      return;
    }
    if (data.type === 'update-install') {
      $('[data-action="release-download"]').disabled = data.busy;
      $('[data-release-note]').textContent = data.text;
      return;
    }
    if (data.type === 'release-checking') { releaseState = 'checking'; return; }
    if (data.type === 'release') {
      const button = $('[data-action="release-download"]');
      releaseState = !data.confirmed ? 'unknown' : data.tag ? 'available' : 'current';
      const note = $('[data-release-note]');
      if (button.dataset.tag !== (data.tag || '')) note.textContent = '';
      button.dataset.tag = data.tag || '';
      button.title = data.tag ? data.tag + ' · 다운로드 후 업데이트 및 재실행' : '';
      if (data.announce && data.tag) note.textContent = '새 버전 ' + data.tag;
      if (waitingForRelease && data.manual) { waitingForRelease = false; showReleaseResult(); }
      return;
    }
    if (data.type === 'accountInput') {
      if (!accountDialog.open && !guide.open) {
        accountError.textContent = '';
        accountDialog.showModal();
        accountInput.focus();
      }
      return;
    }
    if (data.type === 'accountInvalid') {
      accountError.textContent = 'SteamID64 또는 올바른 Steam 프로필 주소를 입력하세요.';
      return;
    }
    if (data.type === 'accountAccepted') {
      if (accountDialog.open) accountDialog.close();
      return;
    }
    if (data.type === 'notice') { toast(data.message); return; }
    if (data.type !== 'state') return;
    const rowsChanged = Array.isArray(data.matches) || data.changed?.length || data.removed?.length;
    if (Array.isArray(data.matches)) {
      visibleMatches.clear();
      data.matches.forEach(item => visibleMatches.set(item.id,item));
    } else {
      (data.removed || []).forEach(id => visibleMatches.delete(id));
      (data.changed || []).forEach(item => visibleMatches.set(item.id,item));
    }
    data.matches = rowsChanged || !currentState ? Array.from(visibleMatches.values()) : currentState.matches;
    currentState = data;
    $('[data-action="more-history"]').hidden = !data.moreHistory;
    $('[data-live]').checked = !!data.liveEnabled;
    const liveSetting = $('[data-live-setting]');
    liveSetting.textContent = data.liveEnabled ? (data.paused ? '켜짐 · 수집 일시정지' : '켜짐') : '꺼짐';
    liveSetting.toggleAttribute('data-enabled', !!data.liveEnabled);
    $('[data-live-status]').textContent = data.liveEnabled ? (data.paused ? '일시정지' : data.liveStatus) : '꺼짐';
    showSources(data.sources || []);
    $('[data-scan-time]').textContent = data.lastScan ? '마지막 검색 ' + data.lastScan : '경로 확인 중';
    $('[data-action="scan"]').disabled = data.paused || data.busy;
    if (!guideRestored) {
      guideRestored = true;
      currentTab = data.guideTab;
      optOut.checked = data.guideSuppressed;
      if (!data.guideSeen && !data.guideSuppressed) openGuide(0, true);
    }
    const offline = data.apiStatus !== '연결 정상' && data.apiStatus !== '확인 중';
    root.toggleAttribute('data-paused', !!data.paused || !!data.savedView);
    root.toggleAttribute('data-api-offline', offline);
    $('[data-toggle-label]').textContent = data.paused ? '수집 계속' : '일시정지';
    root.toggleAttribute('data-busy',!!data.busy);
    root.toggleAttribute('data-manual-scan',!!data.manualScan);
    $('[data-status]').textContent=data.paused?'수집 일시정지':data.savedView?'Steam 로그인 대기':'자동 수집 중';
    $('[data-description]').textContent='15초 주기 · 최근 확인 '+(data.lastScan || '—');
    $('[data-run]').textContent=data.paused?'● 수집 일시정지':data.savedView?'● Steam 로그인 대기 · 저장 기록 보기':'● 수집기 실행 중';
    $('[data-api-detail]').textContent=data.apiStatus;
    $('[data-path-mode]').textContent=data.manualFolder?'직접 지정':'자동 탐색';
    $('[data-folder]').textContent = data.folder || (data.busy ? '경로 확인 중' : 'Steam 캐시 폴더를 찾지 못했습니다.');
    $('[data-action="folder"]').disabled = !data.folder;
    $('[data-action="auto-folder"]').hidden = !data.manualFolder;
    $('[data-cache-note]').textContent = data.scanError ? '선택한 캐시 폴더를 읽을 수 없습니다.'
      : !data.folder ? '폴더 지정에서 Steam의 appcache\\httpcache 폴더를 선택하세요.'
      : data.cacheMatches === 0 ? '폴더 확인됨 · 읽을 수 있는 데드락 경기 참조가 없습니다.'
      : Number.isInteger(data.cacheMatches) ? '폴더 확인됨 · 경기 참조 ' + data.cacheMatches + '개'
      : data.paused ? '폴더 확인됨 · 수집을 계속하면 경기 참조를 확인합니다.' : '폴더 확인됨 · 경기 참조 확인 중';
    $('[data-api-state]').textContent = data.apiStatus;
    $('[data-api-note]').textContent = data.lastChecked ? '마지막 확인 ' + data.lastChecked + ' · 이 PC에서 확인한 결과' : '아직 확인한 결과가 없습니다.';

    $('[data-action="health"]').disabled = data.busy;
    $('[data-account-state]').textContent = data.account ? 'Steam 계정 확인됨' : data.savedAccount ? '저장된 계정 · 읽기 전용' : 'Steam 로그인 대기';
    $('[data-account]').textContent = data.account || data.savedAccount || '';
    $('[data-history-note]').textContent = data.savedView && data.savedAccount ? '저장된 전적 · 마지막 확인 '+stamp(data.historyChecked)+' · Steam 로그인 후 수집 재개' : !data.account ? 'Steam에 로그인하면 이전 전적을 불러오고 수집을 시작합니다.'
      : data.historyError && data.historyChecked ? '이력 확인 보류 · 마지막 확인 '+stamp(data.historyChecked)
      : data.historyError ? '내 전적을 불러오지 못했습니다. 다음 조회에서 다시 확인합니다.'
      : data.restoredHistory && data.historyChecked ? '저장된 전적 표시 · 마지막 이력 확인 '+stamp(data.historyChecked)
      : 'Deadlock에서 내 전적 페이지를 넘기면 발견한 경기가 여기에 표시됩니다.';
    if (data.statusNote) $('[data-notice]').textContent = data.statusNote;
    if (rowsChanged || !matchesBody.children.length) renderMatches(data);
    else if (dialog.open) $('[data-detail-retry]').disabled = data.savedView || data.busy || data.paused || data.waiting || data.apiStatus!=='연결 정상';
  });
  send('ready');
})();
