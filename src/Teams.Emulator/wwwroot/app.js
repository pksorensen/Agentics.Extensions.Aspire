// The Teams emulator's web client: chat list, conversation, compose, live updates over SSE.
(function () {
  const $ = id => document.getElementById(id);
  const state = { me: null, apps: new Map(), chats: [], current: null, messages: new Map(), typingTimer: null };
  const params = new URLSearchParams(location.search);

  async function api(path, options) {
    const res = await fetch(path, { credentials: 'same-origin', ...options });
    if (res.status === 401) { location.href = '/signin?returnTo=' + encodeURIComponent(location.pathname + location.search); throw new Error('signed out'); }
    if (!res.ok) throw new Error(`${path}: ${res.status}`);
    return res.json();
  }
  const post = (path, body) => api(path, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify(body) });

  // A chat-list preview: the text without Markdown punctuation, on one line.
  const plain = md => (md || '').replace(/```[\s\S]*?```/g, ' ').replace(/^\s{0,3}(#{1,6}|>|[-*+]|\d+[.)])\s+/gm, '')
    .replace(/[*_`~|]/g, '').replace(/\[([^\]]+)\]\([^)]+\)/g, '$1').replace(/\s+/g, ' ').trim();
  const initials = name => (name || '?').split(/\s+/).filter(Boolean).slice(0, 2).map(p => p[0].toUpperCase()).join('');
  const time = iso => new Date(iso).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
  const shortTime = iso => {
    const d = new Date(iso), now = new Date();
    return d.toDateString() === now.toDateString() ? time(iso) : d.toLocaleDateString([], { day: 'numeric', month: 'numeric' });
  };

  function botAvatar(app, el) {
    el.className = 'avatar bot';
    el.style.background = app?.accentColor || '';
    el.innerHTML = app?.icon ? `<img alt="" src="${app.icon}">` : escapeHtml(initials(app?.shortName));
    return el;
  }

  // ---------------------------------------------------------------- chat list
  function renderChats() {
    const list = $('chats');
    list.innerHTML = '';
    for (const chat of state.chats) {
      const app = state.apps.get(chat.botAppId);
      const li = document.createElement('li');
      li.setAttribute('role', 'option');
      li.dataset.id = chat.id;
      if (state.current?.id === chat.id) li.classList.add('active');
      const av = document.createElement('span');
      li.appendChild(botAvatar(app, av));
      const meta = document.createElement('div');
      meta.className = 'chat-meta';
      meta.innerHTML = `<div class="chat-row"><span class="chat-title"></span><span class="chat-time"></span></div><div class="chat-preview"></div>`;
      meta.querySelector('.chat-title').textContent = chat.title;
      meta.querySelector('.chat-time').textContent = chat.last ? shortTime(chat.last.timestamp) : '';
      meta.querySelector('.chat-preview').textContent = chat.last ? (chat.last.role === 'user' ? 'You: ' : '') + plain(chat.last.preview) : (app?.description || '');
      li.appendChild(meta);
      li.onclick = () => openChat(chat.id);
      list.appendChild(li);
    }
  }

  // ---------------------------------------------------------------- conversation
  async function openChat(id) {
    const chat = state.chats.find(c => c.id === id);
    if (!chat) return;
    state.current = chat;
    const app = state.apps.get(chat.botAppId);
    $('empty').hidden = true; $('pane').hidden = false;
    botAvatar(app, $('head-avatar'));
    $('head-name').textContent = chat.title;
    document.title = `${chat.title} · Teams emulator`;
    $('compose').hidden = !app?.conversational;
    $('notify-only').hidden = !!app?.conversational;
    $('commands-btn').hidden = !(app?.commands?.length);
    renderAbout(app);
    selectTab('chat');
    renderChats();
    const messages = await api(`/api/chats/${encodeURIComponent(id)}/messages`);
    state.messages.set(id, messages);
    renderMessages();
    $('input').focus();
  }

  function renderAbout(app) {
    const commands = (app?.commands || []).map(c => `<dt>${escapeHtml(c.title)}</dt><dd>${escapeHtml(c.description)}</dd>`).join('');
    $('about').innerHTML = `<div class="about-card"><span class="avatar bot" id="about-avatar" style="width:56px;height:56px"></span>
      <h2>${escapeHtml(app?.fullName || app?.shortName || '')}</h2><p class="muted">${escapeHtml(app?.description || '')}</p>
      <dl><dt>Bot app id</dt><dd><code>${escapeHtml(app?.botAppId || '')}</code></dd><dt>Can reply</dt><dd>${app?.conversational ? 'Yes' : 'No, notifications only'}</dd>${commands}</dl></div>`;
    botAvatar(app, $('about-avatar'));
  }

  function selectTab(tab) {
    document.querySelectorAll('.tab').forEach(t => t.classList.toggle('active', t.dataset.tab === tab));
    $('messages').hidden = tab !== 'chat';
    $('about').hidden = tab !== 'about';
  }

  function renderMessages() {
    const box = $('messages');
    const list = state.messages.get(state.current.id) || [];
    const atBottom = box.scrollHeight - box.scrollTop - box.clientHeight < 80;
    box.innerHTML = '';
    let prev = null, prevDay = null;
    for (const m of list) {
      if (m.deleted) continue;
      const day = new Date(m.timestamp).toDateString();
      if (day !== prevDay) {
        const d = document.createElement('div');
        d.className = 'day';
        d.textContent = day === new Date().toDateString() ? 'Today' : new Date(m.timestamp).toLocaleDateString();
        box.appendChild(d); prevDay = day; prev = null;
      }
      const cont = prev && prev.fromId === m.fromId && (new Date(m.timestamp) - new Date(prev.timestamp)) < 5 * 60 * 1000;
      box.appendChild(renderMessage(m, cont));
      prev = m;
    }
    if (atBottom || list.length < 3) box.scrollTop = box.scrollHeight;
  }

  function renderMessage(m, cont) {
    const mine = m.role === 'user';
    const app = state.apps.get(state.current.botAppId);
    const row = document.createElement('div');
    row.className = 'msg' + (mine ? ' mine' : '') + (cont ? ' cont' : '') + (m.streamState === 'streaming' || m.streamState === 'informative' ? ' streaming' : '');
    row.dataset.id = m.id;
    const av = document.createElement('span');
    row.appendChild(mine ? av : botAvatar(app, av));
    const bubble = document.createElement('div');
    bubble.className = 'bubble';
    const head = document.createElement('div');
    head.className = 'msg-head';
    head.innerHTML = `<strong></strong><span>${time(m.timestamp)}</span>${m.edited ? '<span class="edited">Edited</span>' : ''}`;
    head.querySelector('strong').textContent = m.fromName;
    bubble.appendChild(head);

    if (m.text) {
      const body = document.createElement('div');
      body.className = 'md';
      body.innerHTML = mine ? `<p>${escapeHtml(m.text).replace(/\n/g, '<br>')}</p>` : renderMarkdown(m.text);
      bubble.appendChild(body);
    } else if (m.streamState === 'informative' || m.informative) {
      const info = document.createElement('div');
      info.className = 'informative';
      info.innerHTML = '<span class="spinner"></span><span></span>';
      info.lastChild.textContent = m.informative || 'Working on it…';
      bubble.appendChild(info);
    }
    for (const a of m.attachments || []) {
      const el = renderAttachment(a, m);
      if (el) bubble.appendChild(el);
    }
    row.appendChild(bubble);
    if (m.deliveryError) {
      const err = document.createElement('div');
      err.className = 'msg-error';
      err.textContent = m.deliveryError;
      bubble.appendChild(err);
    }
    return row;
  }

  function renderAttachment(a, m) {
    if (a.contentType === 'application/vnd.microsoft.card.adaptive' && window.AdaptiveCards) {
      const host = document.createElement('div');
      host.className = 'card-host';
      try {
        const card = new AdaptiveCards.AdaptiveCard();
        card.hostConfig = new AdaptiveCards.HostConfig({
          fontFamily: 'system-ui, -apple-system, "Segoe UI", Roboto, sans-serif',
          spacing: { small: 4, default: 8, medium: 16, large: 20, extraLarge: 24, padding: 14 },
          containerStyles: { default: { backgroundColor: '#ffffff', foregroundColors: { default: { default: '#242424', subtle: '#616161' }, accent: { default: '#4f52b2', subtle: '#6b6ec4' }, good: { default: '#1e7b34' }, warning: { default: '#8a5a00' }, attention: { default: '#b3261e' } } },
            emphasis: { backgroundColor: '#f5f5f7', foregroundColors: { default: { default: '#242424', subtle: '#616161' } } } },
          actions: { actionsOrientation: 'horizontal', actionAlignment: 'left', buttonSpacing: 8, maxActions: 6, spacing: 'default', showCard: { actionMode: 'inline' } },
        });
        card.onExecuteAction = action => onCardAction(action, m);
        card.parse(a.content);
        const el = card.render();
        if (el) host.appendChild(el);
      } catch (e) {
        host.textContent = 'This card could not be shown: ' + e.message;
      }
      return host;
    }
    if (a.contentType === 'application/vnd.microsoft.card.hero' || a.contentType === 'application/vnd.microsoft.card.thumbnail') {
      const c = a.content || {};
      const hero = document.createElement('div');
      hero.className = 'hero';
      hero.innerHTML = `${c.title ? `<h4>${escapeHtml(c.title)}</h4>` : ''}${c.subtitle ? `<div class="sub">${escapeHtml(c.subtitle)}</div>` : ''}${c.text ? `<div class="md">${renderMarkdown(c.text)}</div>` : ''}<div class="buttons"></div>`;
      for (const b of c.buttons || []) {
        const btn = document.createElement('button');
        btn.textContent = b.title;
        btn.onclick = () => {
          if (b.type === 'openUrl') window.open(b.value, '_blank', 'noopener');
          else if (b.type === 'messageBack') send({ text: b.displayText || b.text, value: b.value });
          else send({ text: typeof b.value === 'string' ? b.value : b.title });
        };
        hero.querySelector('.buttons').appendChild(btn);
      }
      return hero;
    }
    return null;
  }

  function onCardAction(action, m) {
    const type = action.getJsonTypeName();
    if (type === 'Action.OpenUrl') { window.open(action.url, '_blank', 'noopener'); return; }
    if (type === 'Action.Submit') {
      const data = action.data ?? {};
      const msteams = data && data.msteams;
      if (msteams?.type === 'imBack') return send({ text: msteams.value });
      if (msteams?.type === 'messageBack') return send({ text: msteams.displayText || msteams.text, value: msteams.value ?? data });
      return send({ value: typeof data === 'object' ? data : { value: data }, replyToId: m.id });
    }
    if (type === 'Action.Execute') {
      post(`/api/chats/${encodeURIComponent(state.current.id)}/messages/${m.id}/execute`,
        { type: 'Action.Execute', verb: action.verb, data: action.data ?? {}, title: action.title });
    }
  }

  function upsert(conversationId, message) {
    const list = state.messages.get(conversationId);
    if (list) {
      const i = list.findIndex(x => x.id === message.id);
      if (i >= 0) list[i] = message; else list.push(message);
    }
    const chat = state.chats.find(c => c.id === conversationId);
    if (chat && !message.deleted) {
      chat.last = { role: message.role, preview: message.text ? plain(message.text).slice(0, 80) : (message.attachments?.length ? 'Card' : (message.informative || '')), timestamp: message.timestamp };
      state.chats.sort((a, b) => new Date(b.last?.timestamp || 0) - new Date(a.last?.timestamp || 0));
      renderChats();
    }
    if (state.current?.id === conversationId) {
      if (message.role === 'bot') hideTyping();
      const box = $('messages');
      const existing = box.querySelector(`.msg[data-id="${message.id}"]`);
      if (existing && !message.deleted) {
        const fresh = renderMessage(message, existing.classList.contains('cont'));
        const atBottom = box.scrollHeight - box.scrollTop - box.clientHeight < 80;
        existing.replaceWith(fresh);
        if (atBottom) box.scrollTop = box.scrollHeight;
      } else if (!existing && !message.deleted) {
        // Append rather than re-render, so cards keep what the person has typed or chosen.
        const all = state.messages.get(conversationId) || [];
        const prev = all[all.length - 2];
        const day = new Date(message.timestamp).toDateString();
        if (!box.querySelector('.msg') || (prev && new Date(prev.timestamp).toDateString() !== day)) { renderMessages(); return; }
        const cont = prev && prev.fromId === message.fromId && (new Date(message.timestamp) - new Date(prev.timestamp)) < 5 * 60 * 1000;
        box.appendChild(renderMessage(message, cont));
        box.scrollTop = box.scrollHeight;
      } else {
        renderMessages();
      }
    }
  }

  function showTyping(name) {
    $('typing-text').textContent = `${name} is typing…`;
    $('typing').hidden = false;
    clearTimeout(state.typingTimer);
    state.typingTimer = setTimeout(hideTyping, 4000);
  }
  function hideTyping() { $('typing').hidden = true; clearTimeout(state.typingTimer); }

  // ---------------------------------------------------------------- compose
  async function send(body) {
    if (!state.current) return;
    try { await post(`/api/chats/${encodeURIComponent(state.current.id)}/messages`, body); }
    catch (e) { console.error(e); }
  }

  function wireCompose() {
    const input = $('input');
    const sync = () => {
      $('send').disabled = !input.value.trim();
      input.style.height = 'auto';
      input.style.height = Math.min(input.scrollHeight, 160) + 'px';
    };
    input.addEventListener('input', sync);
    input.addEventListener('keydown', e => {
      if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); $('compose').requestSubmit(); }
    });
    $('compose').addEventListener('submit', e => {
      e.preventDefault();
      const text = input.value.trim();
      if (!text) return;
      input.value = ''; sync();
      $('commands').hidden = true;
      send({ text });
    });
    $('commands-btn').onclick = () => {
      const app = state.apps.get(state.current?.botAppId);
      const box = $('commands');
      box.innerHTML = `<div class="commands-title">Commands from ${escapeHtml(app?.shortName || '')}</div>`;
      for (const c of app?.commands || []) {
        const b = document.createElement('button');
        b.type = 'button';
        b.innerHTML = `<strong></strong><span></span>`;
        b.firstChild.textContent = c.title; b.lastChild.textContent = c.description;
        b.onclick = () => { box.hidden = true; send({ text: c.title }); };
        box.appendChild(b);
      }
      box.hidden = !box.hidden;
    };
    document.querySelectorAll('.tab').forEach(t => t.onclick = () => selectTab(t.dataset.tab));
    $('me').onclick = e => { e.stopPropagation(); $('me-menu').hidden = !$('me-menu').hidden; };
    document.addEventListener('click', () => { $('me-menu').hidden = true; });
  }

  // ---------------------------------------------------------------- live feed
  function connect() {
    const source = new EventSource('/api/events');
    source.onmessage = e => {
      const evt = JSON.parse(e.data);
      if (evt.type === 'message') upsert(evt.conversationId, evt.message);
      else if (evt.type === 'typing' && state.current?.id === evt.conversationId) showTyping(evt.fromName);
    };
    source.onerror = () => { /* EventSource reconnects by itself */ };
  }

  async function start() {
    state.me = await api('/api/me');
    $('me').textContent = state.me.initials;
    $('me').title = state.me.name;
    $('me-name').textContent = state.me.name;
    $('me-upn').textContent = state.me.upn || '';
    $('emu-name').textContent = state.me.emulator;
    for (const app of await api('/api/apps')) state.apps.set(app.botAppId, app);
    state.chats = await api('/api/chats');
    wireCompose();
    connect();
    renderChats();
    const wanted = params.get('bot');
    const first = state.chats.find(c => wanted && c.botAppId === wanted) || state.chats[0];
    if (first) await openChat(first.id);
  }

  start().catch(e => console.error(e));
})();
