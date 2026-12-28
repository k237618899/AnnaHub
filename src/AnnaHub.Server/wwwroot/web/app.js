(function () {
  'use strict';

  const PREFS_KEY = 'anna_web_prefs';
  const COMMON_EMOJIS = [
    '😀', '😄', '😁', '😆', '😂', '🤣', '😊', '😍',
    '😘', '😎', '🤔', '😅', '😭', '😤', '😴', '🥳',
    '👍', '👎', '👏', '🙏', '👌', '🤝', '❤️', '💜',
    '🔥', '✨', '🎉', '🐾', '☕', '🍵', '🎵', '📌'
  ];

  const el = {
    loginOverlay: document.getElementById('login-overlay'),
    loginForm: document.getElementById('login-form'),
    loginProtocol: document.getElementById('login-protocol'),
    loginServerUrl: document.getElementById('login-server-url'),
    loginToken: document.getElementById('login-token'),
    loginError: document.getElementById('login-error'),
    loginSubmit: document.getElementById('login-submit'),

    appShell: document.getElementById('app-shell'),
    mobileBackBtn: document.getElementById('mobile-back-btn'),
    selfAvatar: document.getElementById('self-avatar'),
    selfName: document.getElementById('self-name'),
    statusDot: document.getElementById('status-dot'),
    statusText: document.getElementById('status-text'),
    syncBtn: document.getElementById('sync-btn'),
    settingsBtn: document.getElementById('settings-btn'),
    logoutBtn: document.getElementById('logout-btn'),

    workspace: document.getElementById('workspace'),
    navTabs: Array.from(document.querySelectorAll('.nav-tab')),
    searchInput: document.getElementById('search-input'),
    filterChips: document.getElementById('filter-chips'),
    sidebarList: document.getElementById('sidebar-list'),

    chatHeader: document.getElementById('chat-header'),
    chatHeaderTitle: document.getElementById('chat-header-title'),
    chatHeaderSub: document.getElementById('chat-header-sub'),
    muteChatBtn: document.getElementById('mute-chat-btn'),
    pinChatBtn: document.getElementById('pin-chat-btn'),
    olderBtn: document.getElementById('older-btn'),
    emptyState: document.getElementById('empty-state'),
    messagesScroll: document.getElementById('messages-scroll'),
    replyBar: document.getElementById('reply-bar'),
    replyBarText: document.getElementById('reply-bar-text'),
    replyCancelBtn: document.getElementById('reply-cancel-btn'),
    popoverPanel: document.getElementById('popover-panel'),
    composer: document.getElementById('composer'),
    emojiBtn: document.getElementById('emoji-btn'),
    attachBtn: document.getElementById('attach-btn'),
    voiceBtn: document.getElementById('voice-btn'),
    fileInput: document.getElementById('file-input'),
    composerInput: document.getElementById('composer-input'),
    sendBtn: document.getElementById('send-btn'),

    settingsModal: document.getElementById('settings-modal'),
    settingsCloseBtn: document.getElementById('settings-close-btn'),
    settingMuteGroups: document.getElementById('setting-mute-groups'),
    settingNotifications: document.getElementById('setting-notifications'),
    settingServerDisplay: document.getElementById('setting-server-display'),
    settingRequestNotif: document.getElementById('setting-request-notif'),

    lightboxModal: document.getElementById('lightbox-modal'),
    lightboxCloseBtn: document.getElementById('lightbox-close-btn'),
    lightboxImg: document.getElementById('lightbox-img'),
    toastBanner: document.getElementById('toast-banner')
  };

  const state = {
    prefs: loadPrefs(),
    platforms: [],
    chats: new Map(),      // chat_id -> HubChatDto
    contacts: [],
    groups: [],
    messages: new Map(),   // chat_id -> HubMessageDto[]
    activeTab: 'chats',
    platformFilter: 'all',
    searchQuery: '',
    activeChatId: null,
    activeChatPlatform: null,
    renderedChatId: null,
    stickToBottom: true,
    sidebarRaf: 0,
    expandedFriendGroups: new Set(),
    historyCursor: null,
    hasMoreHistory: false,
    isLoadingHistory: false,
    openGen: 0,
    replyTarget: null,
    stickers: [],
    stickersCount: 48,
    stickersLoaded: false,
    stickersPromise: null,
    stickersPrewarmed: false,
    popoverMode: null,     // null | 'emoji' | 'sticker'
    recorder: null,
    recordChunks: [],
    recordStream: null,
    toastTimer: null
  };

  function createClientForProtocol(protocol) {
    const opts = { onEvent: handleHubEvent, onStatusChange: handleStatusChange };
    if (protocol === 'onebot11' && typeof window.OneBot11WebClient === 'function') {
      return new window.OneBot11WebClient(opts);
    }
    return new window.AnnaHubClient(opts);
  }

  let activeProtocol = (() => {
    try { return localStorage.getItem('anna_web_protocol') || 'annahub'; } catch { return 'annahub'; }
  })();
  let client = createClientForProtocol(activeProtocol);

  function loadPrefs() {
    try {
      const raw = localStorage.getItem(PREFS_KEY);
      if (raw) {
        const parsed = JSON.parse(raw);
        return {
          muteGroups: parsed.muteGroups !== false,
          notifications: parsed.notifications !== false
        };
      }
    } catch {
      // ignore
    }
    return { muteGroups: true, notifications: true };
  }

  function savePrefs() {
    try {
      localStorage.setItem(PREFS_KEY, JSON.stringify(state.prefs));
    } catch {
      // ignore
    }
  }

  function showToast(text, durationMs) {
    if (!text) return;
    el.toastBanner.textContent = text;
    el.toastBanner.classList.remove('hidden');
    if (state.toastTimer) clearTimeout(state.toastTimer);
    state.toastTimer = setTimeout(() => {
      el.toastBanner.classList.add('hidden');
      state.toastTimer = null;
    }, durationMs || 2600);
  }

  function clearChildren(node) {
    while (node.firstChild) node.removeChild(node.firstChild);
  }

  function formatTime(ms) {
    if (!ms || ms <= 0) return '';
    const d = new Date(ms);
    if (isNaN(d.getTime())) return '';
    const now = new Date();
    const sameDay = d.getFullYear() === now.getFullYear() &&
      d.getMonth() === now.getMonth() &&
      d.getDate() === now.getDate();
    const hh = String(d.getHours()).padStart(2, '0');
    const mm = String(d.getMinutes()).padStart(2, '0');
    if (sameDay) return hh + ':' + mm;
    return (d.getMonth() + 1) + '/' + d.getDate() + ' ' + hh + ':' + mm;
  }

  function buildInitial(title) {
    const t = (title || '?').trim();
    return t ? t.charAt(0).toUpperCase() : '?';
  }

  const MAX_CONCURRENT_HUB_AVATARS = 4;
  const hubAvatarQueue = [];
  let activeHubAvatars = 0;
  const avatarFailedUntil = new Map();
  const avatarLoadedUrls = new Set();

  function isHubMediaUrl(url) {
    if (!url) return false;
    try {
      const parsed = new URL(url, window.location.origin);
      return parsed.pathname.startsWith('/media/');
    } catch {
      return false;
    }
  }

  function pumpHubAvatarQueue() {
    while (activeHubAvatars < MAX_CONCURRENT_HUB_AVATARS && hubAvatarQueue.length > 0) {
      const task = hubAvatarQueue.shift();
      if (!task || !task.img.isConnected) continue;
      activeHubAvatars++;
      const finish = () => {
        activeHubAvatars = Math.max(0, activeHubAvatars - 1);
        pumpHubAvatarQueue();
      };
      task.img.addEventListener('load', () => {
        avatarLoadedUrls.add(task.url);
        avatarFailedUntil.delete(task.url);
        finish();
      }, { once: true });
      task.img.addEventListener('error', () => {
        if (task.attempt < 1 && task.img.isConnected) {
          finish();
          setTimeout(() => {
            if (task.img.isConnected) {
              hubAvatarQueue.push({ img: task.img, url: task.url, initial: task.initial, box: task.box, attempt: task.attempt + 1 });
              pumpHubAvatarQueue();
            }
          }, 800);
          return;
        }
        avatarFailedUntil.set(task.url, Date.now() + 60000);
        clearChildren(task.box);
        task.box.textContent = task.initial;
        finish();
      }, { once: true });
      task.img.src = task.url;
    }
  }

  const INITIAL_AVATAR_PALETTE = [
    '#5B6EE1', '#2B7DE9', '#0EA5A4', '#16A34A', '#D97706',
    '#E11D48', '#9333EA', '#6D28D9', '#0284C7', '#4F46E5'
  ];

  function colorForInitial(title) {
    const s = (title || '?').trim();
    let hash = 0;
    for (let i = 0; i < s.length; i++) {
      hash = ((hash << 5) - hash + s.charCodeAt(i)) | 0;
    }
    return INITIAL_AVATAR_PALETTE[Math.abs(hash) % INITIAL_AVATAR_PALETTE.length];
  }

  function applyInitialAvatar(box, title) {
    box.textContent = buildInitial(title);
    box.style.background = colorForInitial(title);
    box.style.color = '#FFFFFF';
  }

  function createAvatarElement(rawAvatarUrl, title, className) {
    const box = document.createElement('div');
    box.className = className || 'avatar';
    const initial = buildInitial(title);
    const resolved = client.resolveMediaUrl(rawAvatarUrl);

    if (!resolved) {
      applyInitialAvatar(box, title);
      return box;
    }

    const failedAt = avatarFailedUntil.get(resolved);
    if (failedAt && failedAt > Date.now()) {
      applyInitialAvatar(box, title);
      return box;
    }

    const img = document.createElement('img');
    img.alt = title || '';
    img.decoding = 'async';

    if (isHubMediaUrl(resolved) && !avatarLoadedUrls.has(resolved)) {
      img.style.display = 'none';
      img.addEventListener('load', () => {
        img.style.display = '';
        box.style.background = '';
        box.style.color = '';
        box.textContent = '';
        box.appendChild(img);
      }, { once: true });
      applyInitialAvatar(box, title);
      box.appendChild(img);
      hubAvatarQueue.push({ img, url: resolved, initial, box, attempt: 0 });
      queueMicrotask(pumpHubAvatarQueue);
      return box;
    }

    img.loading = 'lazy';
    img.src = resolved;
    img.addEventListener('error', () => {
      clearChildren(box);
      applyInitialAvatar(box, title);
    });
    box.appendChild(img);
    return box;
  }

  function buildPreview(segments) {
    if (!Array.isArray(segments) || segments.length === 0) return '';
    const parts = [];
    for (const seg of segments) {
      if (!seg) continue;
      if (seg.type === 'text' && seg.text) parts.push(seg.text);
      else if (seg.type === 'image') parts.push('[Image]');
      else if (seg.type === 'video') parts.push('[Video]');
      else if (seg.type === 'audio') parts.push('[Voice]');
      else if (seg.type === 'file') parts.push('[File]');
      else if (seg.type === 'reply') parts.push('[Reply]');
      else if (seg.type === 'forward') parts.push('[Forward]');
    }
    return parts.join(' ').replace(/\s+/g, ' ').trim();
  }

  function handleStatusChange(status, detail) {
    el.statusDot.classList.remove('connected', 'error');
    if (status === 'connected') {
      el.statusDot.classList.add('connected');
      el.statusText.textContent = 'Connected';
    } else if (status === 'connecting') {
      el.statusText.textContent = 'Connecting...';
    } else if (status === 'reconnecting') {
      el.statusText.textContent = detail || 'Reconnecting...';
    } else if (status === 'error') {
      el.statusDot.classList.add('error');
      el.statusText.textContent = detail || 'Error';
    } else {
      el.statusText.textContent = 'Offline';
    }
  }

  async function performLogin(serverUrl, token, isAuto, protocol) {
    const selectedProto = protocol || (el.loginProtocol ? el.loginProtocol.value : 'annahub');
    if (selectedProto !== activeProtocol) {
      try { client.disconnect(); } catch { /* ignore */ }
      activeProtocol = selectedProto;
      client = createClientForProtocol(activeProtocol);
    }
    try { localStorage.setItem('anna_web_protocol', activeProtocol); } catch { /* ignore */ }

    el.loginError.classList.add('hidden');
    el.loginSubmit.disabled = true;
    el.loginSubmit.textContent = '連線中...';

    try {
      await client.connect({ serverUrl, token });
      client.saveConfig({ serverUrl, token });
      el.loginOverlay.classList.add('hidden');
      el.appShell.classList.remove('hidden');
      el.settingServerDisplay.textContent = client.origin || serverUrl;
      await syncAll();
    } catch (err) {
      const msg = err && err.message ? err.message : '無法連線至伺服器';
      el.loginError.textContent = msg;
      el.loginError.classList.remove('hidden');
      if (isAuto) {
        el.loginOverlay.classList.remove('hidden');
        el.appShell.classList.add('hidden');
      }
    } finally {
      el.loginSubmit.disabled = false;
      el.loginSubmit.textContent = '連線登入';
    }
  }

  async function syncAll() {
    el.syncBtn.disabled = true;
    try {
      const [platforms, chatsPage, contacts, groups] = await Promise.all([
        client.call('platforms.list', null, {}).catch(() => []),
        client.call('chats.list', 'all', { limit: 200 }).catch(() => ({ items: [] })),
        client.call('contacts.list', 'all', {}).catch(() => []),
        client.call('groups.list', 'all', {}).catch(() => [])
      ]);

      state.platforms = Array.isArray(platforms) ? platforms : [];
      state.contacts = Array.isArray(contacts) ? contacts : [];
      state.groups = Array.isArray(groups) ? groups : [];

      const chatItems = chatsPage && Array.isArray(chatsPage.items) ? chatsPage.items : [];
      for (const c of chatItems) {
        if (!c || !c.chat_id) continue;
        state.chats.set(c.chat_id, c);
      }

      updateSelfHeader();
      renderFilterChips();
      renderSidebar();
      if (state.activeChatId) updateChatHeader();

      if (!state.didInitialPushSync) {
        state.didInitialPushSync = true;
        ensureWebPushSubscribed(true).catch(() => {});
        try {
          const urlChatId = new URLSearchParams(window.location.search).get('chat_id');
          if (urlChatId) {
            const c = state.chats.get(urlChatId);
            if (c) {
              openChat(c.chat_id, c.platform, c.title, c.chat_type, c.avatar_url);
            } else {
              openChat(urlChatId, window.AnnaHubClient.extractPlatformCode(urlChatId), urlChatId, '', '');
            }
          }
        } catch {
          // ignore invalid query params
        }
      }
    } finally {
      el.syncBtn.disabled = false;
    }
    scheduleStickerPreload();
  }

  function resolveSelfAvatarUrl(primary) {
    if (!primary) return '';
    if (primary.avatar_url) return client.resolveMediaUrl(primary.avatar_url);

    const selfId = primary.self_id || '';
    if (selfId) {
      const chat = state.chats.get(selfId);
      if (chat && chat.avatar_url) return client.resolveMediaUrl(chat.avatar_url);
      const contact = state.contacts.find((u) => u && u.user_id === selfId && u.avatar_url);
      if (contact) return client.resolveMediaUrl(contact.avatar_url);

      const plat = (primary.platform || window.AnnaHubClient.extractPlatformCode(selfId)).toLowerCase();
      if (plat === 'qq') {
        const m = /(\d{5,15})$/.exec(selfId);
        if (m) return 'https://q1.qlogo.cn/g?b=qq&nk=' + m[1] + '&s=100';
      }
    }
    return '';
  }

  function getPrimaryPlatform() {
    return state.platforms.find((p) => p && p.connected && (p.self_name || p.self_id)) || state.platforms[0] || null;
  }

  function updateSelfHeader() {
    const primary = getPrimaryPlatform();
    clearChildren(el.selfAvatar);
    if (primary) {
      const label = primary.self_name || primary.self_id || 'AnnaNext';
      el.selfName.textContent = label;
      const initial = buildInitial(label);
      const avatarUrl = resolveSelfAvatarUrl(primary);
      if (avatarUrl) {
        const img = document.createElement('img');
        img.src = avatarUrl;
        img.alt = label;
        img.addEventListener('error', () => {
          clearChildren(el.selfAvatar);
          el.selfAvatar.textContent = initial;
        });
        el.selfAvatar.appendChild(img);
      } else {
        el.selfAvatar.textContent = initial;
      }
    } else {
      el.selfName.textContent = 'AnnaNext';
      el.selfAvatar.textContent = 'A';
    }
  }

  function getKnownPlatformCodes() {
    const set = new Set();
    for (const p of state.platforms) {
      if (p && p.platform) set.add(String(p.platform).toLowerCase());
    }
    for (const c of state.chats.values()) {
      const code = (c.platform || window.AnnaHubClient.extractPlatformCode(c.chat_id)).toLowerCase();
      if (code) set.add(code);
    }
    return Array.from(set);
  }

  function renderFilterChips() {
    clearChildren(el.filterChips);
    const codes = ['all', ...getKnownPlatformCodes()];
    if (state.platformFilter !== 'all' && !codes.includes(state.platformFilter)) {
      state.platformFilter = 'all';
    }

    for (const code of codes) {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'chip' + (state.platformFilter === code ? ' active' : '');
      btn.textContent = code === 'all' ? 'All' : window.AnnaHubClient.platformMeta(code).label;
      btn.addEventListener('click', () => {
        state.platformFilter = code;
        renderFilterChips();
        renderSidebar();
      });
      el.filterChips.appendChild(btn);
    }
  }

  function scheduleRenderSidebar() {
    if (state.sidebarRaf) return;
    state.sidebarRaf = requestAnimationFrame(() => {
      state.sidebarRaf = 0;
      renderSidebar();
    });
  }

  function updateChatItemElement(btn, chat) {
    const plat = (chat.platform || window.AnnaHubClient.extractPlatformCode(chat.chat_id)).toLowerCase();
    const meta = window.AnnaHubClient.platformMeta(plat);
    const isActive = state.activeChatId === chat.chat_id;
    btn.classList.toggle('active', isActive);

    const titleRow = btn.querySelector('.chat-title-row');
    if (titleRow) {
      let badge = titleRow.querySelector('.platform-badge');
      const wantBadge = state.platformFilter === 'all' && !!plat;
      if (wantBadge) {
        if (!badge) {
          badge = document.createElement('span');
          badge.className = 'platform-badge';
          titleRow.insertBefore(badge, titleRow.firstChild);
        }
        if (badge.textContent !== meta.short) badge.textContent = meta.short;
        if (badge.style.background !== meta.color) badge.style.background = meta.color;
      } else if (badge) {
        badge.remove();
      }
      const titleEl = titleRow.querySelector('.chat-title');
      const titleText = chat.title || chat.chat_id;
      if (titleEl && titleEl.textContent !== titleText) titleEl.textContent = titleText;
    }

    const preview = btn.querySelector('.chat-preview');
    const previewText = chat.last_message_preview || '';
    if (preview && preview.textContent !== previewText) preview.textContent = previewText;

    const timeEl = btn.querySelector('.chat-time');
    const timeText = formatTime(chat.last_message_time);
    if (timeEl && timeEl.textContent !== timeText) timeEl.textContent = timeText;

    const ind = btn.querySelector('.chat-indicators');
    if (ind) {
      let mute = ind.querySelector('.mute-icon');
      const isGroup = window.AnnaHubClient.isGroupLike(chat.chat_type, chat.chat_id);
      const showMuted = !!chat.is_muted || (isGroup && !!state.prefs.muteGroups);
      if (showMuted) {
        if (!mute) {
          mute = document.createElement('span');
          mute.className = 'mute-icon';
          mute.textContent = '🔇';
          ind.insertBefore(mute, ind.firstChild);
        }
      } else if (mute) {
        mute.remove();
      }

      let unread = ind.querySelector('.unread-pill');
      if (chat.unread_count > 0) {
        const unreadText = String(chat.unread_count > 999 ? '999+' : chat.unread_count);
        if (!unread) {
          unread = document.createElement('span');
          unread.className = 'unread-pill';
          ind.appendChild(unread);
        }
        if (unread.textContent !== unreadText) unread.textContent = unreadText;
      } else if (unread) {
        unread.remove();
      }
    }
  }

  function renderSidebar() {
    const query = state.searchQuery.trim().toLowerCase();
    const filter = state.platformFilter;

    if (state.activeTab === 'chats') {
      const items = Array.from(state.chats.values()).filter((c) => {
        const plat = (c.platform || window.AnnaHubClient.extractPlatformCode(c.chat_id)).toLowerCase();
        if (filter !== 'all' && plat !== filter) return false;
        if (query) {
          const title = (c.title || '').toLowerCase();
          const id = (c.chat_id || '').toLowerCase();
          if (!title.includes(query) && !id.includes(query)) return false;
        }
        return true;
      });

      items.sort((a, b) => {
        if (!!a.is_pinned !== !!b.is_pinned) return a.is_pinned ? -1 : 1;
        return (b.last_message_time || 0) - (a.last_message_time || 0);
      });

      // If previous view wasn't chats, clear once before keyed reconciliation.
      if (el.sidebarList.dataset.mode !== 'chats') {
        clearChildren(el.sidebarList);
        el.sidebarList.dataset.mode = 'chats';
      }

      const existingById = new Map();
      for (const node of Array.from(el.sidebarList.children)) {
        const id = node.dataset && node.dataset.chatId;
        if (id) existingById.set(id, node);
        else node.remove();
      }

      const keepIds = new Set();
      let cursor = el.sidebarList.firstElementChild;
      for (const chat of items) {
        keepIds.add(chat.chat_id);
        let btn = existingById.get(chat.chat_id);
        if (btn) {
          updateChatItemElement(btn, chat);
        } else {
          btn = buildChatItem(chat);
        }
        if (btn !== cursor) {
          el.sidebarList.insertBefore(btn, cursor);
        } else {
          cursor = cursor.nextElementSibling;
        }
      }

      for (const [id, node] of existingById.entries()) {
        if (!keepIds.has(id)) node.remove();
      }
      return;
    }

    if (state.activeTab === 'friends') {
      el.sidebarList.dataset.mode = 'friends';
      clearChildren(el.sidebarList);

      const items = state.contacts.filter((u) => {
        const plat = (u.platform || window.AnnaHubClient.extractPlatformCode(u.user_id)).toLowerCase();
        if (filter !== 'all' && plat !== filter) return false;
        if (query) {
          const name = ((u.remark || '') + ' ' + (u.display_name || '') + ' ' + (u.user_id || '')).toLowerCase();
          if (!name.includes(query)) return false;
        }
        return true;
      });

      const groupMap = new Map();
      const groupOrderMap = new Map();
      for (const u of items) {
        const cat = (u.category_name || '').trim() || '未分組';
        if (!groupMap.has(cat)) {
          groupMap.set(cat, []);
          groupOrderMap.set(cat, typeof u.category_order === 'number' ? u.category_order : 0);
        } else {
          const curOrder = groupOrderMap.get(cat);
          const uOrder = typeof u.category_order === 'number' ? u.category_order : 0;
          if (uOrder < curOrder) groupOrderMap.set(cat, uOrder);
        }
        groupMap.get(cat).push(u);
      }

      const groupNames = Array.from(groupMap.keys()).sort((a, b) => {
        if (a === '未分組' && b !== '未分組') return 1;
        if (b === '未分組' && a !== '未分組') return -1;
        const oa = groupOrderMap.get(a) || 0;
        const ob = groupOrderMap.get(b) || 0;
        if (oa !== ob) return oa - ob;
        return a.localeCompare(b);
      });

      for (const groupName of groupNames) {
        const members = groupMap.get(groupName);
        const isExpanded = !!query || state.expandedFriendGroups.has(groupName);

        const header = document.createElement('button');
        header.type = 'button';
        header.className = 'friend-group-header';
        const arrow = document.createElement('span');
        arrow.className = 'friend-group-arrow';
        arrow.textContent = isExpanded ? '▾' : '▸';
        const label = document.createElement('span');
        label.textContent = groupName;
        const count = document.createElement('span');
        count.className = 'friend-group-count';
        count.textContent = String(members.length);
        header.appendChild(arrow);
        header.appendChild(label);
        header.appendChild(count);
        header.addEventListener('click', () => {
          if (state.expandedFriendGroups.has(groupName)) {
            state.expandedFriendGroups.delete(groupName);
          } else {
            state.expandedFriendGroups.add(groupName);
          }
          renderSidebar();
        });
        el.sidebarList.appendChild(header);

        if (isExpanded) {
          for (const u of members) {
            const title = u.remark || u.display_name || u.user_id;
            const btn = buildDirectoryItem(u.user_id, u.platform, title, u.avatar_url, '');
            btn.addEventListener('click', () => openChat(u.user_id, u.platform, title, 'private', u.avatar_url));
            el.sidebarList.appendChild(btn);
          }
        }
      }
      return;
    }

    if (state.activeTab === 'groups') {
      const items = state.groups.filter((g) => {
        const plat = (g.platform || window.AnnaHubClient.extractPlatformCode(g.group_id)).toLowerCase();
        if (filter !== 'all' && plat !== filter) return false;
        if (query) {
          const name = ((g.name || '') + ' ' + (g.group_id || '')).toLowerCase();
          if (!name.includes(query)) return false;
        }
        return true;
      });

      if (el.sidebarList.dataset.mode !== 'groups') {
        clearChildren(el.sidebarList);
        el.sidebarList.dataset.mode = 'groups';
      }

      const existingById = new Map();
      for (const node of Array.from(el.sidebarList.children)) {
        const id = node.dataset && node.dataset.groupId;
        if (id) existingById.set(id, node);
        else node.remove();
      }

      const keepIds = new Set();
      let cursor = el.sidebarList.firstElementChild;
      for (const g of items) {
        const gid = g.group_id;
        keepIds.add(gid);
        const title = g.name || gid;
        const sub = g.member_count ? g.member_count + ' members' : '';
        const plat = (g.platform || window.AnnaHubClient.extractPlatformCode(gid)).toLowerCase();
        const meta = window.AnnaHubClient.platformMeta(plat);
        let btn = existingById.get(gid);
        if (btn) {
          btn.classList.toggle('active', state.activeChatId === gid);
          const titleRow = btn.querySelector('.chat-title-row');
          if (titleRow) {
            let badge = titleRow.querySelector('.platform-badge');
            const wantBadge = state.platformFilter === 'all' && !!plat;
            if (wantBadge) {
              if (!badge) {
                badge = document.createElement('span');
                badge.className = 'platform-badge';
                titleRow.insertBefore(badge, titleRow.firstChild);
              }
              if (badge.textContent !== meta.short) badge.textContent = meta.short;
              if (badge.style.background !== meta.color) badge.style.background = meta.color;
            } else if (badge) {
              badge.remove();
            }
            const titleEl = titleRow.querySelector('.chat-title');
            if (titleEl && titleEl.textContent !== title) titleEl.textContent = title;
          }
          const preview = btn.querySelector('.chat-preview');
          if (preview && preview.textContent !== sub) preview.textContent = sub;
        } else {
          btn = buildDirectoryItem(gid, g.platform, title, g.avatar_url, sub);
          btn.dataset.groupId = gid;
          btn.addEventListener('click', () => openChat(gid, g.platform, title, 'group', g.avatar_url));
        }
        if (btn !== cursor) {
          el.sidebarList.insertBefore(btn, cursor);
        } else {
          cursor = cursor.nextElementSibling;
        }
      }

      for (const [id, node] of existingById.entries()) {
        if (!keepIds.has(id)) node.remove();
      }
    }
  }

  function buildChatItem(chat) {
    const plat = (chat.platform || window.AnnaHubClient.extractPlatformCode(chat.chat_id)).toLowerCase();
    const meta = window.AnnaHubClient.platformMeta(plat);

    const btn = document.createElement('button');
    btn.type = 'button';
    btn.dataset.chatId = chat.chat_id;
    btn.className = 'chat-item' + (state.activeChatId === chat.chat_id ? ' active' : '');
    btn.addEventListener('click', () => {
      const latest = state.chats.get(chat.chat_id) || chat;
      const latestPlat = (latest.platform || plat).toLowerCase();
      openChat(latest.chat_id, latestPlat, latest.title, latest.chat_type, latest.avatar_url);
    });

    btn.appendChild(createAvatarElement(chat.avatar_url, chat.title || chat.chat_id, 'avatar'));

    const metaBox = document.createElement('div');
    metaBox.className = 'chat-meta';

    const titleRow = document.createElement('div');
    titleRow.className = 'chat-title-row';

    if (state.platformFilter === 'all' && plat) {
      const badge = document.createElement('span');
      badge.className = 'platform-badge';
      badge.style.background = meta.color;
      badge.textContent = meta.short;
      titleRow.appendChild(badge);
    }

    const titleEl = document.createElement('span');
    titleEl.className = 'chat-title';
    titleEl.textContent = chat.title || chat.chat_id;
    titleRow.appendChild(titleEl);
    metaBox.appendChild(titleRow);

    const preview = document.createElement('div');
    preview.className = 'chat-preview';
    preview.textContent = chat.last_message_preview || '';
    metaBox.appendChild(preview);

    btn.appendChild(metaBox);

    const side = document.createElement('div');
    side.className = 'chat-side';

    const timeEl = document.createElement('span');
    timeEl.className = 'chat-time';
    timeEl.textContent = formatTime(chat.last_message_time);
    side.appendChild(timeEl);

    const ind = document.createElement('div');
    ind.className = 'chat-indicators';
    if (chat.is_muted || (window.AnnaHubClient.isGroupLike(chat.chat_type, chat.chat_id) && state.prefs.muteGroups)) {
      const mute = document.createElement('span');
      mute.className = 'mute-icon';
      mute.textContent = '🔇';
      ind.appendChild(mute);
    }
    if (chat.unread_count > 0) {
      const unread = document.createElement('span');
      unread.className = 'unread-pill';
      unread.textContent = String(chat.unread_count > 999 ? '999+' : chat.unread_count);
      ind.appendChild(unread);
    }
    side.appendChild(ind);
    btn.appendChild(side);

    return btn;
  }

  function buildDirectoryItem(id, platform, title, avatarUrl, subtitle) {
    const plat = (platform || window.AnnaHubClient.extractPlatformCode(id)).toLowerCase();
    const meta = window.AnnaHubClient.platformMeta(plat);

    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'chat-item';
    btn.appendChild(createAvatarElement(avatarUrl, title, 'avatar'));

    const metaBox = document.createElement('div');
    metaBox.className = 'chat-meta';
    const titleRow = document.createElement('div');
    titleRow.className = 'chat-title-row';

    if (plat) {
      const badge = document.createElement('span');
      badge.className = 'platform-badge';
      badge.style.background = meta.color;
      badge.textContent = meta.short;
      titleRow.appendChild(badge);
    }

    const titleEl = document.createElement('span');
    titleEl.className = 'chat-title';
    titleEl.textContent = title;
    titleRow.appendChild(titleEl);
    metaBox.appendChild(titleRow);

    if (subtitle) {
      const subEl = document.createElement('div');
      subEl.className = 'chat-preview';
      subEl.textContent = subtitle;
      metaBox.appendChild(subEl);
    }

    btn.appendChild(metaBox);
    return btn;
  }

  function updateChatHeader() {
    if (!state.activeChatId) return;
    const chat = state.chats.get(state.activeChatId);
    const plat = (chat && chat.platform) || state.activeChatPlatform || window.AnnaHubClient.extractPlatformCode(state.activeChatId);
    el.chatHeaderTitle.textContent = (chat && chat.title) || state.activeChatId;
    el.chatHeaderSub.textContent = window.AnnaHubClient.platformMeta(plat).label;
    el.muteChatBtn.classList.toggle('active', !!(chat && chat.is_muted));
    el.pinChatBtn.classList.toggle('active', !!(chat && chat.is_pinned));
    el.olderBtn.classList.toggle('hidden', !state.hasMoreHistory);
    el.olderBtn.disabled = state.isLoadingHistory;
    el.olderBtn.textContent = state.isLoadingHistory ? 'Loading...' : 'Older';
  }

  async function openChat(chatId, platform, title, chatType, avatarUrl) {
    if (!chatId) return;
    state.openGen += 1;
    const gen = state.openGen;

    const plat = (platform || window.AnnaHubClient.extractPlatformCode(chatId)).toLowerCase();
    state.activeChatId = chatId;
    state.activeChatPlatform = plat;
    state.historyCursor = null;
    state.hasMoreHistory = false;
    state.isLoadingHistory = false;
    clearReplyTarget();
    closePopover();

    if (!state.chats.has(chatId)) {
      state.chats.set(chatId, {
        platform: plat,
        chat_id: chatId,
        chat_type: chatType || (window.AnnaHubClient.isGroupLike('', chatId) ? 'group' : 'private'),
        title: title || chatId,
        avatar_url: avatarUrl || '',
        last_message_preview: '',
        last_message_time: 0,
        unread_count: 0,
        is_pinned: false,
        is_muted: false
      });
    }

    const chat = state.chats.get(chatId);
    if (chat) {
      chat.unread_count = 0;
    }
    client.call('chats.mark_read', plat, { chat_id: chatId }).catch(() => {});

    el.workspace.classList.add('chat-open');
    el.appShell.classList.add('chat-open');
    el.emptyState.classList.add('hidden');
    el.chatHeader.classList.remove('hidden');
    el.messagesScroll.classList.remove('hidden');
    el.composer.classList.remove('hidden');

    renderSidebar();
    renderMessages(true);
    updateChatHeader();

    await loadHistoryPage(gen, false);
    if (gen === state.openGen && window.innerWidth >= 768) {
      el.composerInput.focus();
    }
  }

  async function loadHistoryPage(gen, prepend) {
    if (!state.activeChatId || state.isLoadingHistory) return;
    const chatId = state.activeChatId;
    const plat = state.activeChatPlatform;

    state.isLoadingHistory = true;
    updateChatHeader();

    const prevScrollHeight = el.messagesScroll.scrollHeight;
    const prevScrollTop = el.messagesScroll.scrollTop;

    try {
      const params = { chat_id: chatId, limit: 20 };
      if (prepend && state.historyCursor) {
        params.cursor = state.historyCursor;
      }

      const page = await client.call('messages.history', plat, params);
      if (gen !== state.openGen || state.activeChatId !== chatId) return;

      const items = page && Array.isArray(page.items) ? page.items : [];
      state.historyCursor = page && page.next_cursor ? page.next_cursor : null;
      state.hasMoreHistory = !!(page && page.has_more);

      mergeMessages(chatId, items);
      renderMessages(!prepend);

      if (prepend) {
        const delta = el.messagesScroll.scrollHeight - prevScrollHeight;
        el.messagesScroll.scrollTop = prevScrollTop + Math.max(0, delta);
      }
    } catch (err) {
      if (gen === state.openGen) {
        showToast('載入訊息失敗：' + (err && err.message ? err.message : '未知錯誤'));
      }
    } finally {
      if (gen === state.openGen) {
        state.isLoadingHistory = false;
        updateChatHeader();
      }
    }
  }

  function mergeMessages(chatId, incoming) {
    const existing = state.messages.get(chatId) || [];
    const byId = new Map();
    for (const m of existing) {
      if (m && m.message_id) byId.set(m.message_id, m);
    }
    for (const m of incoming) {
      if (m && m.message_id) byId.set(m.message_id, m);
    }
    const merged = Array.from(byId.values());
    merged.sort((a, b) => (a.timestamp || 0) - (b.timestamp || 0));
    state.messages.set(chatId, merged);
  }

  function scrollToBottomNow() {
    el.messagesScroll.scrollTop = el.messagesScroll.scrollHeight;
  }

  function isMessagesNearBottom() {
    const gap = el.messagesScroll.scrollHeight - el.messagesScroll.scrollTop - el.messagesScroll.clientHeight;
    return gap < 140;
  }

  function renderMessages(scrollToBottom) {
    state.renderedChatId = state.activeChatId;
    clearChildren(el.messagesScroll);
    const list = state.messages.get(state.activeChatId) || [];
    for (const msg of list) {
      el.messagesScroll.appendChild(buildMessageRow(msg));
    }
    if (scrollToBottom) {
      state.stickToBottom = true;
      scrollToBottomNow();
      requestAnimationFrame(scrollToBottomNow);
    }
  }

  function appendOrUpdateMessageRow(msg, forceScroll) {
    if (state.renderedChatId !== state.activeChatId) {
      renderMessages(forceScroll || state.stickToBottom);
      return;
    }
    const id = msg && msg.message_id ? String(msg.message_id) : '';
    const existing = id
      ? Array.from(el.messagesScroll.children).find((n) => n.dataset && n.dataset.msgId === id)
      : null;
    const row = buildMessageRow(msg);
    if (existing) {
      existing.replaceWith(row);
    } else {
      el.messagesScroll.appendChild(row);
    }
    if (forceScroll || state.stickToBottom) {
      state.stickToBottom = true;
      scrollToBottomNow();
      requestAnimationFrame(scrollToBottomNow);
    }
  }

  function buildMessageRow(msg) {
    const row = document.createElement('div');
    if (msg && msg.message_id) row.dataset.msgId = String(msg.message_id);
    row.className = 'msg-row' + (msg.is_outgoing ? ' out' : '');

    const activeChat = state.chats.get(msg.chat_id || state.activeChatId);
    const peerAvatarFallback = activeChat && !window.AnnaHubClient.isGroupLike(activeChat.chat_type, activeChat.chat_id)
      ? activeChat.avatar_url
      : '';
    const isTeamsOut = !!msg.is_outgoing && (
      ((msg.platform || '').toLowerCase() === 'teams') ||
      String(msg.chat_id || state.activeChatId || '').toLowerCase().startsWith('teams:')
    );
    const qqPlat = isTeamsOut
      ? (state.platforms.find((p) => p && (p.platform || '').toLowerCase() === 'qq' && p.connected)
        || state.platforms.find((p) => p && (p.platform || '').toLowerCase() === 'qq'))
      : null;
    const avatarSrc = isTeamsOut
      ? (resolveSelfAvatarUrl(qqPlat) || resolveSelfAvatarUrl(getPrimaryPlatform()) || msg.sender_avatar_url)
      : (msg.sender_avatar_url || (msg.is_outgoing ? resolveSelfAvatarUrl(getPrimaryPlatform()) : peerAvatarFallback));
    row.appendChild(createAvatarElement(avatarSrc, msg.sender_name || msg.sender_id, 'msg-avatar'));

    const wrap = document.createElement('div');
    wrap.className = 'msg-bubble-wrap';

    const meta = document.createElement('div');
    meta.className = 'msg-meta';
    const sender = document.createElement('span');
    sender.textContent = msg.sender_name || msg.sender_id || '';
    const time = document.createElement('span');
    time.textContent = formatTime(msg.timestamp);
    meta.appendChild(sender);
    meta.appendChild(time);
    wrap.appendChild(meta);

    const bubble = document.createElement('div');
    bubble.className = 'msg-bubble' + (msg.is_recalled ? ' msg-recalled' : '');

    if (msg.is_recalled) {
      bubble.textContent = '[訊息已撤回]';
    } else {
      const segs = Array.isArray(msg.segments) ? msg.segments : [];
      if (segs.length === 0) {
        bubble.textContent = '';
      }
      for (const seg of segs) {
        const node = buildSegmentElement(msg, seg);
        if (node) bubble.appendChild(node);
      }
    }

    wrap.appendChild(bubble);

    if (!msg.is_recalled && msg.message_id) {
      const replyBtn = document.createElement('button');
      replyBtn.type = 'button';
      replyBtn.className = 'msg-reply-btn';
      replyBtn.textContent = 'Reply';
      replyBtn.addEventListener('click', () => setReplyTarget(msg));
      wrap.appendChild(replyBtn);
    }

    row.appendChild(wrap);
    return row;
  }

  const PENDING_IMG_PLACEHOLDER_RE = /\[attachment:\s*([^\]]+?\.(?:png|jpe?g|gif|webp|bmp))\]|\[image\]/gi;

  function buildPendingImageCard(msg, fileName) {
    const isStale = msg && msg.timestamp && (Date.now() - Number(msg.timestamp)) > 5 * 60 * 1000;
    const card = document.createElement('div');
    card.className = 'msg-img-loading' + (isStale ? ' is-stale' : '');
    if (!isStale) {
      const spinner = document.createElement('span');
      spinner.className = 'msg-img-spinner';
      spinner.setAttribute('aria-hidden', 'true');
      card.appendChild(spinner);
    }
    const meta = document.createElement('span');
    meta.className = 'msg-img-loading-text';
    const label = document.createElement('span');
    label.textContent = isStale ? '圖片暫未載入' : '圖片載入中...';
    meta.appendChild(label);
    if (fileName) {
      const name = document.createElement('span');
      name.className = 'msg-img-loading-name';
      name.textContent = fileName;
      meta.appendChild(name);
    }
    card.appendChild(meta);
    return card;
  }

  function buildTextSegment(msg, text) {
    const raw = String(text || '');
    const isTeams = msg && msg.platform === 'teams';
    if (!isTeams || (!raw.includes('[attachment:') && !raw.includes('[image]'))) {
      const span = document.createElement('span');
      span.textContent = raw;
      return span;
    }
    const frag = document.createDocumentFragment();
    let lastIdx = 0;
    let matched = false;
    PENDING_IMG_PLACEHOLDER_RE.lastIndex = 0;
    let m;
    while ((m = PENDING_IMG_PLACEHOLDER_RE.exec(raw)) !== null) {
      matched = true;
      const before = raw.slice(lastIdx, m.index).trim();
      if (before) {
        const span = document.createElement('span');
        span.textContent = before;
        frag.appendChild(span);
      }
      frag.appendChild(buildPendingImageCard(msg, (m[1] || '').trim()));
      lastIdx = PENDING_IMG_PLACEHOLDER_RE.lastIndex;
    }
    if (!matched) {
      const span = document.createElement('span');
      span.textContent = raw;
      return span;
    }
    const after = raw.slice(lastIdx).trim();
    if (after) {
      const span = document.createElement('span');
      span.textContent = after;
      frag.appendChild(span);
    }
    return frag;
  }

  function buildSegmentElement(msg, seg) {
    if (!seg) return null;

    if (seg.type === 'text') {
      return buildTextSegment(msg, seg.text || '');
    }

    if (seg.type === 'reply') {
      const box = document.createElement('div');
      box.className = 'msg-reply';
      box.textContent = '回覆 ' + (seg.target_name || seg.target_id || '') + (seg.text ? '：' + seg.text : '');
      return box;
    }

    if (seg.type === 'image') {
      return buildImageSegment(msg, seg);
    }

    if (seg.type === 'video') {
      return buildOnDemandMediaSegment(msg, seg, 'video', '點擊載入影片');
    }

    if (seg.type === 'audio') {
      return buildOnDemandMediaSegment(msg, seg, 'audio', '點擊載入語音');
    }

    if (seg.type === 'file') {
      const resolved = client.resolveMediaUrl(seg.url);
      if (resolved) {
        const a = document.createElement('a');
        a.className = 'msg-file';
        a.href = resolved;
        a.target = '_blank';
        a.rel = 'noopener noreferrer';
        a.textContent = '📎 ' + (seg.file_name || '下載檔案');
        return a;
      }
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'msg-media-btn';
      btn.textContent = '📎 ' + (seg.file_name || '解析檔案');
      btn.addEventListener('click', async () => {
        btn.disabled = true;
        try {
          const fresh = await resolveSegmentMedia(msg, seg, true);
          if (fresh) window.open(fresh, '_blank', 'noopener,noreferrer');
          else showToast('無法取得檔案連結');
        } finally {
          btn.disabled = false;
        }
      });
      return btn;
    }

    if (seg.text) {
      const span = document.createElement('span');
      span.textContent = seg.text;
      return span;
    }
    return null;
  }

  function buildImageSegment(msg, seg) {
    const holder = document.createElement('div');
    const url = client.resolveMediaUrl(seg.url);

    const renderRetry = () => {
      clearChildren(holder);
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'msg-media-btn';
      btn.textContent = '🖼 圖片載入失敗，點擊重試';
      btn.addEventListener('click', async () => {
        btn.disabled = true;
        btn.textContent = '重新載入中...';
        try {
          const fresh = await resolveSegmentMedia(msg, seg, false);
          if (fresh) {
            seg.url = fresh;
            renderImg(fresh);
          } else {
            btn.disabled = false;
            btn.textContent = '🖼 找不到圖片，點擊再試';
          }
        } catch {
          btn.disabled = false;
          btn.textContent = '🖼 重試失敗，點擊再試';
        }
      });
      holder.appendChild(btn);
    };

    const renderImg = (src) => {
      clearChildren(holder);
      const img = document.createElement('img');
      img.className = 'msg-media-img';
      img.src = src;
      img.alt = seg.file_name || 'image';
      img.loading = 'lazy';
      img.addEventListener('load', () => {
        if (state.stickToBottom) scrollToBottomNow();
      });
      img.addEventListener('click', () => {
        el.lightboxImg.src = src;
        el.lightboxModal.classList.remove('hidden');
      });
      img.addEventListener('error', renderRetry);
      holder.appendChild(img);
    };

    if (url) {
      renderImg(url);
    } else if (seg.file_id) {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'msg-media-btn';
      btn.textContent = '🖼 點擊載入圖片';
      btn.addEventListener('click', async () => {
        btn.disabled = true;
        btn.textContent = '載入中...';
        const fresh = await resolveSegmentMedia(msg, seg, false);
        if (fresh) {
          seg.url = fresh;
          renderImg(fresh);
        } else {
          renderRetry();
        }
      });
      holder.appendChild(btn);
    } else {
      renderRetry();
    }

    return holder;
  }

  function buildOnDemandMediaSegment(msg, seg, tagName, label) {
    const holder = document.createElement('div');
    const url = client.resolveMediaUrl(seg.url);

    const renderPlayer = (src) => {
      clearChildren(holder);
      const media = document.createElement(tagName);
      media.className = tagName === 'video' ? 'msg-video' : 'msg-audio';
      media.controls = true;
      media.preload = 'none';
      media.src = src;
      holder.appendChild(media);
    };

    if (url) {
      renderPlayer(url);
      return holder;
    }

    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'msg-media-btn';
    btn.textContent = (tagName === 'video' ? '🎬 ' : '🔊 ') + label;
    btn.addEventListener('click', async () => {
      btn.disabled = true;
      btn.textContent = '準備中（轉碼/下載可能需要數秒）...';
      try {
        const fresh = await resolveSegmentMedia(msg, seg, false);
        if (fresh) {
          seg.url = fresh;
          renderPlayer(fresh);
        } else {
          btn.disabled = false;
          btn.textContent = '載入失敗，點擊重試';
        }
      } catch {
        btn.disabled = false;
        btn.textContent = '載入失敗，點擊重試';
      }
    });
    holder.appendChild(btn);
    return holder;
  }

  async function resolveSegmentMedia(msg, seg, isFile) {
    const plat = msg.platform || state.activeChatPlatform || window.AnnaHubClient.extractPlatformCode(msg.chat_id);
    // 1. Try messages.get first (re-fetches from Telegram/source if cache was evicted or server restarted)
    if (msg.chat_id && msg.message_id) {
      try {
        const freshMsg = await client.call('messages.get', plat, {
          chat_id: msg.chat_id,
          message_id: msg.message_id
        });
        if (freshMsg && Array.isArray(freshMsg.segments)) {
          const match = freshMsg.segments.find((s) =>
            s && s.type === seg.type && ((seg.file_id && s.file_id === seg.file_id) || s.url)
          );
          if (match && match.url) {
            return client.resolveMediaUrl(match.url);
          }
        }
      } catch {
        // fallback to media.resolve / file.resolve
      }
    }

    // 2. Fallback to media.resolve / file.resolve
    if (seg.file_id) {
      const action = isFile ? 'file.resolve' : 'media.resolve';
      const params = isFile
        ? { chat_id: msg.chat_id, file_id: seg.file_id }
        : { resource_id: seg.file_id };
      const res = await client.call(action, plat, params, 60000);
      if (res && res.url) {
        return client.resolveMediaUrl(res.url);
      }
    }
    return '';
  }

  function setReplyTarget(msg) {
    state.replyTarget = msg;
    const preview = buildPreview(msg.segments).slice(0, 40);
    el.replyBarText.textContent = '回覆 ' + (msg.sender_name || msg.sender_id || '') + ': ' + preview;
    el.replyBar.classList.remove('hidden');
    el.composerInput.focus();
  }

  function clearReplyTarget() {
    state.replyTarget = null;
    el.replyBar.classList.add('hidden');
    el.replyBarText.textContent = '';
  }

  async function sendSegments(segments) {
    if (!state.activeChatId || !Array.isArray(segments) || segments.length === 0) return;
    const chatId = state.activeChatId;
    const plat = state.activeChatPlatform;
    const replyTo = state.replyTarget ? state.replyTarget.message_id : null;
    clearReplyTarget();

    const clientMsgId = 'web_' + Date.now() + '_' + Math.random().toString(16).slice(2, 8);
    const primary = getPrimaryPlatform();
    const optimistic = {
      platform: plat,
      chat_id: chatId,
      message_id: clientMsgId,
      sender_id: primary ? primary.self_id : 'me',
      sender_name: primary ? (primary.self_name || 'Me') : 'Me',
      sender_avatar_url: resolveSelfAvatarUrl(primary),
      timestamp: Date.now(),
      is_outgoing: true,
      segments,
      reply_to_message_id: replyTo || undefined,
      _optimistic: true
    };

    mergeMessages(chatId, [optimistic]);
    updateChatFromMessage(optimistic, false);
    if (state.activeChatId === chatId) {
      appendOrUpdateMessageRow(optimistic, true);
    }
    scheduleRenderSidebar();

    try {
      const sent = await client.call('messages.send', plat, {
        chat_id: chatId,
        segments,
        reply_to_message_id: replyTo || undefined,
        client_msg_id: clientMsgId
      });

      if (sent && sent.message_id) {
        const list = state.messages.get(chatId) || [];
        const tempIdx = list.findIndex((m) => m && m.message_id === clientMsgId);
        if (tempIdx >= 0) list.splice(tempIdx, 1);
        mergeMessages(chatId, [sent]);
        updateChatFromMessage(sent, false);
        if (state.activeChatId === chatId) {
          const tempEl = Array.from(el.messagesScroll.children).find((n) => n.dataset && n.dataset.msgId === clientMsgId);
          const realEl = buildMessageRow(sent);
          if (tempEl) tempEl.replaceWith(realEl);
          else appendOrUpdateMessageRow(sent, false);
        }
        scheduleRenderSidebar();
      }
    } catch (err) {
      const tempEl = Array.from(el.messagesScroll.children).find((n) => n.dataset && n.dataset.msgId === clientMsgId);
      if (tempEl) tempEl.remove();
      const list = state.messages.get(chatId) || [];
      const tempIdx = list.findIndex((m) => m && m.message_id === clientMsgId);
      if (tempIdx >= 0) list.splice(tempIdx, 1);
      throw err;
    }
  }

  function updateChatFromMessage(msg, shouldNotify) {
    const chatId = msg.chat_id;
    if (!chatId) return;
    const plat = (msg.platform || window.AnnaHubClient.extractPlatformCode(chatId)).toLowerCase();
    let chat = state.chats.get(chatId);
    if (!chat) {
      chat = {
        platform: plat,
        chat_id: chatId,
        chat_type: window.AnnaHubClient.isGroupLike('', chatId) ? 'group' : 'private',
        title: msg.sender_name || chatId,
        avatar_url: '',
        last_message_preview: '',
        last_message_time: 0,
        unread_count: 0,
        is_pinned: false,
        is_muted: window.AnnaHubClient.isGroupLike('', chatId) && state.prefs.muteGroups
      };
      state.chats.set(chatId, chat);
    }

    if ((msg.timestamp || 0) >= (chat.last_message_time || 0)) {
      chat.last_message_time = msg.timestamp || Date.now();
      chat.last_message_preview = buildPreview(msg.segments);
      chat.last_message_id = msg.message_id;
    }

    const isActive = state.activeChatId === chatId && !document.hidden;
    if (!msg.is_outgoing && !isActive) {
      chat.unread_count = (chat.unread_count || 0) + 1;
    }

    if (shouldNotify && !msg.is_outgoing && !isActive && state.prefs.notifications) {
      const isGroup = window.AnnaHubClient.isGroupLike(chat.chat_type, chat.chat_id);
      const muted = !!chat.is_muted || (isGroup && state.prefs.muteGroups);
      if (!muted && 'Notification' in window && Notification.permission === 'granted') {
        try {
          new Notification(chat.title || chatId, {
            body: (msg.sender_name ? msg.sender_name + ': ' : '') + buildPreview(msg.segments),
            icon: '/web/icon.png'
          });
        } catch {
          // ignore notification errors on restricted environments
        }
      }
    }
  }

  function handleHubEvent(evt) {
    const name = evt.event;
    const data = evt.data;
    if (!data) return;

    if (name === 'message.created' && data.chat_id) {
      const replaceIds = [data.replaced_message_id, data.client_msg_id].filter((v) => !!v && v !== data.message_id);
      let replacedOldId = null;
      if (replaceIds.length > 0) {
        const list = state.messages.get(data.chat_id) || [];
        const idx = list.findIndex((m) => m && replaceIds.includes(m.message_id));
        if (idx >= 0) {
          replacedOldId = list[idx].message_id;
          list.splice(idx, 1);
          state.messages.set(data.chat_id, list);
        }
      }
      mergeMessages(data.chat_id, [data]);
      updateChatFromMessage(data, true);
      if (state.activeChatId === data.chat_id) {
        if (replacedOldId && state.renderedChatId === state.activeChatId) {
          const oldNode = Array.from(el.messagesScroll.children).find((n) => n.dataset && n.dataset.msgId === String(replacedOldId));
          const dupNode = data.message_id
            ? Array.from(el.messagesScroll.children).find((n) => n.dataset && n.dataset.msgId === String(data.message_id))
            : null;
          if (oldNode && dupNode && oldNode !== dupNode) {
            oldNode.remove();
            dupNode.replaceWith(buildMessageRow(data));
          } else if (oldNode) {
            oldNode.replaceWith(buildMessageRow(data));
          } else {
            appendOrUpdateMessageRow(data, false);
          }
        } else {
          const shouldScroll = !!data.is_outgoing || state.stickToBottom || isMessagesNearBottom();
          appendOrUpdateMessageRow(data, shouldScroll);
        }
      }
      scheduleRenderSidebar();
      return;
    }

    if (name === 'message.updated' && data.chat_id && data.message_id) {
      mergeMessages(data.chat_id, [data]);
      if (state.activeChatId === data.chat_id) appendOrUpdateMessageRow(data, false);
      return;
    }

    if (name === 'message.recalled' && data.chat_id && data.message_id) {
      const list = state.messages.get(data.chat_id) || [];
      let targetMsg = null;
      for (const m of list) {
        if (m.message_id === data.message_id) {
          m.is_recalled = true;
          targetMsg = m;
        }
      }
      if (state.activeChatId === data.chat_id && targetMsg) appendOrUpdateMessageRow(targetMsg, false);
      return;
    }

    if (name === 'chat.read' && data.chat_id) {
      const existing = state.chats.get(data.chat_id);
      if (existing && (existing.unread_count || 0) !== 0) {
        existing.unread_count = 0;
        scheduleRenderSidebar();
      }
      return;
    }

    if (name === 'message.read' && data.chat_id && data.still_unread_count === 0) {
      const existing = state.chats.get(data.chat_id);
      if (existing && (existing.unread_count || 0) !== 0) {
        existing.unread_count = 0;
        scheduleRenderSidebar();
      }
      return;
    }

    if (name === 'chat.updated' && data.chat_id) {
      const existing = state.chats.get(data.chat_id) || {};
      const merged = Object.assign({}, existing, data);
      if (!data.avatar_url && existing.avatar_url) merged.avatar_url = existing.avatar_url;
      // Preserve unread/pin/mute flags against partial chat.updated payloads whose C# defaults are 0/false.
      merged.unread_count = Math.max(existing.unread_count || 0, data.unread_count || 0);
      if (existing.is_pinned && !data.is_pinned) merged.is_pinned = true;
      if (existing.is_muted && !data.is_muted) merged.is_muted = true;
      state.chats.set(data.chat_id, merged);
      scheduleRenderSidebar();
      if (state.activeChatId === data.chat_id) updateChatHeader();
      return;
    }

    if (name === 'platforms.updated' || name === 'platform.status') {
      client.call('platforms.list', null, {}).then((platforms) => {
        if (Array.isArray(platforms)) {
          state.platforms = platforms;
          updateSelfHeader();
          renderFilterChips();
        }
      }).catch(() => {});
    }
  }

  function closePopover() {
    state.popoverMode = null;
    el.popoverPanel.classList.add('hidden');
    clearChildren(el.popoverPanel);
  }

  function warmStickerImages(urls) {
    if (!Array.isArray(urls) || urls.length === 0) return;
    const queue = urls.slice(0, 48).map((u) => client.resolveMediaUrl(u)).filter(Boolean);
    let idx = 0;
    const workers = Math.min(4, queue.length);
    const next = () => {
      if (idx >= queue.length) return;
      const src = queue[idx++];
      const img = new Image();
      img.decoding = 'async';
      img.onload = next;
      img.onerror = next;
      img.src = src;
    };
    for (let i = 0; i < workers; i++) next();
  }

  function preloadStickers(forceRefresh = false) {
    if (state.stickersLoaded && !forceRefresh) return Promise.resolve(state.stickers);
    if (state.stickersPromise && !forceRefresh) return state.stickersPromise;
    state.stickersPromise = client.call('stickers.list', 'qq', { count: state.stickersCount })
      .then((list) => {
        state.stickers = Array.isArray(list) ? list : [];
        state.stickersLoaded = true;
        if (!state.stickersPrewarmed) {
          state.stickersPrewarmed = true;
          warmStickerImages(state.stickers);
        }
        return state.stickers;
      })
      .catch(() => {
        if (!state.stickersLoaded) state.stickers = [];
        return state.stickers;
      })
      .finally(() => {
        state.stickersPromise = null;
      });
    return state.stickersPromise;
  }

  function scheduleStickerPreload() {
    if (state.stickersLoaded || state.stickersPromise) return;
    const hasQq = state.platforms.some((p) => p && (p.platform || '').toLowerCase() === 'qq' && p.connected);
    if (!hasQq) return;
    const run = () => { preloadStickers(); };
    if (typeof window.requestIdleCallback === 'function') {
      window.requestIdleCallback(run, { timeout: 2500 });
    } else {
      setTimeout(run, 1500);
    }
  }

  async function openEmojiPopover(mode) {
    if (state.popoverMode === mode && !el.popoverPanel.classList.contains('hidden')) {
      closePopover();
      return;
    }
    state.popoverMode = mode;
    clearChildren(el.popoverPanel);
    el.popoverPanel.classList.remove('hidden');

    const tabs = document.createElement('div');
    tabs.className = 'popover-tabs';
    const eTab = document.createElement('button');
    eTab.type = 'button';
    eTab.className = 'chip' + (mode === 'emoji' ? ' active' : '');
    eTab.textContent = 'Emoji';
    eTab.addEventListener('click', () => {
      state.popoverMode = null;
      openEmojiPopover('emoji');
    });
    const sTab = document.createElement('button');
    sTab.type = 'button';
    sTab.className = 'chip' + (mode === 'sticker' ? ' active' : '');
    sTab.textContent = 'Stickers';
    sTab.addEventListener('click', () => {
      state.popoverMode = null;
      openEmojiPopover('sticker');
    });
    tabs.appendChild(eTab);
    tabs.appendChild(sTab);
    el.popoverPanel.appendChild(tabs);

    if (mode === 'emoji') {
      const grid = document.createElement('div');
      grid.className = 'emoji-grid';
      for (const em of COMMON_EMOJIS) {
        const b = document.createElement('button');
        b.type = 'button';
        b.className = 'emoji-item';
        b.textContent = em;
        b.addEventListener('click', () => {
          el.composerInput.value += em;
          el.composerInput.focus();
        });
        grid.appendChild(b);
      }
      el.popoverPanel.appendChild(grid);
      return;
    }

    const grid = document.createElement('div');
    grid.className = 'sticker-grid';
    el.popoverPanel.appendChild(grid);

    if (!state.stickersLoaded) {
      const loading = document.createElement('div');
      loading.textContent = '載入收藏表情中...';
      loading.style.fontSize = '12px';
      grid.appendChild(loading);
      await preloadStickers();
      clearChildren(grid);
    }

    if (state.stickers.length === 0) {
      const empty = document.createElement('div');
      empty.textContent = '沒有可用的收藏表情';
      empty.style.fontSize = '12px';
      grid.appendChild(empty);
      return;
    }

    for (const rawUrl of state.stickers) {
      const resolved = client.resolveMediaUrl(rawUrl);
      if (!resolved) continue;
      const b = document.createElement('button');
      b.type = 'button';
      b.className = 'sticker-item';
      const img = document.createElement('img');
      img.src = resolved;
      img.loading = 'lazy';
      img.alt = 'sticker';
      b.appendChild(img);
      b.addEventListener('click', async () => {
        closePopover();
        try {
          await sendSegments([{ type: 'image', url: rawUrl }]);
        } catch (err) {
          showToast('傳送貼圖失敗：' + err.message);
        }
      });
      grid.appendChild(b);
    }

    if (state.stickers.length > 0 && state.stickers.length >= Math.min(20, state.stickersCount) && state.stickersCount < 300) {
      const moreBtn = document.createElement('button');
      moreBtn.type = 'button';
      moreBtn.className = 'btn-secondary';
      moreBtn.style.gridColumn = '1 / -1';
      moreBtn.style.marginTop = '6px';
      moreBtn.textContent = '載入更多表情...';
      moreBtn.addEventListener('click', async () => {
        const prevScroll = el.popoverPanel.scrollTop;
        moreBtn.disabled = true;
        moreBtn.textContent = '載入中...';
        state.stickersCount += 48;
        state.stickersLoaded = false;
        state.stickersPrewarmed = false;
        state.popoverMode = null;
        await openEmojiPopover('sticker');
        requestAnimationFrame(() => {
          el.popoverPanel.scrollTop = prevScroll;
        });
      });
      grid.appendChild(moreBtn);
    }
  }

  async function toggleVoiceRecording() {
    if (state.recorder && state.recorder.state === 'recording') {
      state.recorder.stop();
      return;
    }
    if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia || typeof MediaRecorder === 'undefined') {
      showToast('目前瀏覽器不支援語音錄製（請確認使用 HTTPS 或現代瀏覽器）');
      return;
    }

    try {
      const stream = await navigator.mediaDevices.getUserMedia({ audio: true });
      const chunks = [];
      const recorder = new MediaRecorder(stream);
      state.recordStream = stream;
      state.recorder = recorder;
      state.recordChunks = chunks;
      el.voiceBtn.classList.add('recording');
      showToast('錄音中，再次點擊停止並發送', 2000);

      recorder.addEventListener('dataavailable', (e) => {
        if (e.data && e.data.size > 0) chunks.push(e.data);
      });

      recorder.addEventListener('stop', async () => {
        el.voiceBtn.classList.remove('recording');
        if (state.recordStream) {
          state.recordStream.getTracks().forEach((t) => t.stop());
          state.recordStream = null;
        }
        state.recorder = null;

        const mime = recorder.mimeType || 'audio/webm';
        const blob = new Blob(chunks, { type: mime });
        if (blob.size < 256) {
          showToast('錄音太短，已取消');
          return;
        }

        const ext = mime.includes('mp4') ? '.m4a' : (mime.includes('ogg') ? '.ogg' : '.webm');
        try {
          showToast('上傳語音中...');
          const uploaded = await client.uploadMedia(blob, 'voice_' + Date.now() + ext, mime);
          await sendSegments([{ type: 'audio', url: uploaded.url, file_name: 'voice' + ext, mime_type: mime }]);
        } catch (err) {
          showToast('語音傳送失敗：' + err.message);
        }
      });

      recorder.start();
    } catch (err) {
      el.voiceBtn.classList.remove('recording');
      showToast('無法存取麥克風：' + (err && err.message ? err.message : '權限被拒絕'));
    }
  }

  // Event Bindings
  el.loginForm.addEventListener('submit', (e) => {
    e.preventDefault();
    performLogin(el.loginServerUrl.value, el.loginToken.value, false, el.loginProtocol ? el.loginProtocol.value : 'annahub');
  });

  if (el.loginProtocol) {
    el.loginProtocol.addEventListener('change', () => {
      el.loginServerUrl.placeholder = el.loginProtocol.value === 'onebot11'
        ? '例如 ws://127.0.0.1:3001'
        : '例如 https://hub.example.com:5100（留空使用同源位址）';
    });
  }

  el.syncBtn.addEventListener('click', () => {
    syncAll().then(() => showToast('同步完成')).catch(() => {});
  });

  el.logoutBtn.addEventListener('click', () => {
    client.disconnect();
    client.clearConfig();
    state.chats.clear();
    state.messages.clear();
    state.activeChatId = null;
    el.appShell.classList.add('hidden');
    el.loginOverlay.classList.remove('hidden');
    el.workspace.classList.remove('chat-open');
    el.appShell.classList.remove('chat-open');
  });

  el.mobileBackBtn.addEventListener('click', () => {
    el.workspace.classList.remove('chat-open');
    el.appShell.classList.remove('chat-open');
  });

  for (const tab of el.navTabs) {
    tab.addEventListener('click', () => {
      for (const t of el.navTabs) t.classList.toggle('active', t === tab);
      state.activeTab = tab.dataset.tab || 'chats';
      renderSidebar();
    });
  }

  el.searchInput.addEventListener('input', () => {
    state.searchQuery = el.searchInput.value || '';
    renderSidebar();
  });

  el.olderBtn.addEventListener('click', () => {
    loadHistoryPage(state.openGen, true);
  });

  el.muteChatBtn.addEventListener('click', async () => {
    const chat = state.chats.get(state.activeChatId);
    if (!chat) return;
    const next = !chat.is_muted;
    chat.is_muted = next;
    updateChatHeader();
    renderSidebar();
    await client.call('chats.mute', chat.platform || state.activeChatPlatform, {
      chat_id: chat.chat_id,
      is_muted: next
    }).catch(() => {});
  });

  el.pinChatBtn.addEventListener('click', async () => {
    const chat = state.chats.get(state.activeChatId);
    if (!chat) return;
    const next = !chat.is_pinned;
    chat.is_pinned = next;
    updateChatHeader();
    renderSidebar();
    await client.call('chats.pin', chat.platform || state.activeChatPlatform, {
      chat_id: chat.chat_id,
      is_pinned: next
    }).catch(() => {});
  });

  el.replyCancelBtn.addEventListener('click', clearReplyTarget);
  el.emojiBtn.addEventListener('click', () => openEmojiPopover('emoji'));
  el.attachBtn.addEventListener('click', () => el.fileInput.click());
  el.voiceBtn.addEventListener('click', toggleVoiceRecording);

  async function uploadAndSendFile(file, overrideName) {
    if (!file || !state.activeChatId) return;
    const mime = file.type || 'application/octet-stream';
    const fileName = overrideName || file.name || ('file_' + Date.now());
    try {
      showToast('上傳檔案中...');
      const uploaded = await client.uploadMedia(file, fileName, mime);
      let segType = 'file';
      if (mime.startsWith('image/')) segType = 'image';
      else if (mime.startsWith('video/')) segType = 'video';
      else if (mime.startsWith('audio/')) segType = 'audio';
      await sendSegments([{
        type: segType,
        url: uploaded.url,
        file_name: fileName,
        mime_type: mime
      }]);
    } catch (err) {
      showToast('上傳失敗：' + err.message);
    }
  }

  el.fileInput.addEventListener('change', async () => {
    const file = el.fileInput.files && el.fileInput.files[0];
    el.fileInput.value = '';
    await uploadAndSendFile(file);
  });

  document.addEventListener('paste', async (e) => {
    if (!state.activeChatId || !e.clipboardData) return;
    if (!el.settingsModal.classList.contains('hidden')) return;
    const imageFiles = [];
    const seen = new Set();
    const isImageFile = (f) => {
      if (!f) return false;
      const mime = (f.type || '').toLowerCase();
      if (mime.startsWith('image/')) return true;
      return /\.(png|jpe?g|gif|webp|bmp)$/i.test(f.name || '');
    };
    const pushUnique = (f) => {
      if (!isImageFile(f)) return;
      const key = `${f.name || ''}|${f.size || 0}|${f.type || ''}`;
      if (seen.has(key)) return;
      seen.add(key);
      imageFiles.push(f);
    };
    // Prefer clipboardData.files; only fall back to clipboardData.items when files has no images.
    // Reading both can yield the same screenshot twice with lastModified differing by 1ms.
    if (e.clipboardData.files && e.clipboardData.files.length > 0) {
      for (const f of e.clipboardData.files) {
        pushUnique(f);
      }
    }
    if (imageFiles.length === 0 && e.clipboardData.items) {
      for (const item of e.clipboardData.items) {
        if (item.kind === 'file') {
          pushUnique(item.getAsFile());
        }
      }
    }
    if (imageFiles.length === 0) return;
    e.preventDefault();
    for (const f of imageFiles) {
      const mime = (f.type || 'image/png').toLowerCase();
      const ext = mime.includes('jpeg') || mime.includes('jpg') ? '.jpg'
        : mime.includes('gif') ? '.gif'
        : mime.includes('webp') ? '.webp'
        : mime.includes('bmp') ? '.bmp'
        : '.png';
      const name = (f.name && f.name !== 'image.png') ? f.name : ('pasted_' + Date.now() + ext);
      await uploadAndSendFile(f, name);
    }
  });

  el.composer.addEventListener('submit', async (e) => {
    e.preventDefault();
    const text = (el.composerInput.value || '').trim();
    if (!text) return;
    el.composerInput.value = '';
    el.sendBtn.disabled = true;
    try {
      await sendSegments([{ type: 'text', text }]);
    } catch (err) {
      showToast('發送失敗：' + err.message);
      el.composerInput.value = text;
    } finally {
      el.sendBtn.disabled = false;
      el.composerInput.focus();
    }
  });

  el.settingsBtn.addEventListener('click', () => {
    el.settingMuteGroups.checked = state.prefs.muteGroups;
    el.settingNotifications.checked = state.prefs.notifications;
    el.settingServerDisplay.textContent = client.origin || window.location.origin;
    el.settingsModal.classList.remove('hidden');
  });

  el.settingsCloseBtn.addEventListener('click', () => el.settingsModal.classList.add('hidden'));
  el.settingsModal.addEventListener('click', (e) => {
    if (e.target === el.settingsModal) el.settingsModal.classList.add('hidden');
  });

  el.settingMuteGroups.addEventListener('change', () => {
    state.prefs.muteGroups = el.settingMuteGroups.checked;
    savePrefs();
    scheduleRenderSidebar();
    syncWebPushPreferences().catch(() => {});
  });

  async function syncWebPushPreferences() {
    if (activeProtocol !== 'annahub') return;
    if (!('serviceWorker' in navigator) || !('PushManager' in window)) return;
    const token = client.token || '';
    if (!token) return;
    const reg = await navigator.serviceWorker.ready;
    const sub = await reg.pushManager.getSubscription();
    if (!sub) return;
    const base = client.origin || window.location.origin;
    await fetch(base + '/web/api/push/preferences?access_token=' + encodeURIComponent(token), {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        endpoint: sub.endpoint,
        mute_groups: !!state.prefs.muteGroups
      })
    });
  }

  el.settingNotifications.addEventListener('change', () => {
    state.prefs.notifications = el.settingNotifications.checked;
    savePrefs();
  });

  function urlBase64ToUint8Array(base64String) {
    const padding = '='.repeat((4 - (base64String.length % 4)) % 4);
    const base64 = (base64String + padding).replace(/-/g, '+').replace(/_/g, '/');
    const rawData = window.atob(base64);
    const out = new Uint8Array(rawData.length);
    for (let i = 0; i < rawData.length; i++) {
      out[i] = rawData.charCodeAt(i);
    }
    return out;
  }

  async function ensureWebPushSubscribed(silent) {
    if (activeProtocol !== 'annahub') return false;
    if (!('serviceWorker' in navigator) || !('PushManager' in window)) {
      if (!silent) showToast('此瀏覽器不支援背景 Web Push 推播');
      return false;
    }
    if (!('Notification' in window) || Notification.permission !== 'granted') {
      return false;
    }
    const token = client.token || '';
    if (!token) return false;
    const base = client.origin || window.location.origin;
    try {
      const keyResp = await fetch(base + '/web/api/push/public-key?access_token=' + encodeURIComponent(token));
      if (!keyResp.ok) {
        if (!silent) showToast('後端推播金鑰讀取失敗：' + keyResp.status);
        return false;
      }
      const keyData = await keyResp.json();
      if (!keyData || !keyData.public_key) return false;

      const reg = await navigator.serviceWorker.ready;
      let sub = await reg.pushManager.getSubscription();
      if (!sub) {
        sub = await reg.pushManager.subscribe({
          userVisibleOnly: true,
          applicationServerKey: urlBase64ToUint8Array(keyData.public_key)
        });
      }

      const subJson = sub.toJSON();
      const saveResp = await fetch(base + '/web/api/push/subscribe?access_token=' + encodeURIComponent(token), {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          endpoint: subJson.endpoint,
          keys: subJson.keys,
          mute_groups: !!state.prefs.muteGroups
        })
      });
      if (!saveResp.ok) {
        if (!silent) showToast('推播訂閱儲存失敗：' + saveResp.status);
        return false;
      }
      if (!silent) showToast('已啟用背景推播（Web Push）');
      return true;
    } catch (err) {
      if (!silent) showToast('啟用背景推播失敗：' + (err && err.message ? err.message : String(err)));
      return false;
    }
  }

  el.settingRequestNotif.addEventListener('click', async () => {
    if (!('Notification' in window)) {
      showToast('此瀏覽器不支援桌面通知');
      return;
    }
    const perm = await Notification.requestPermission();
    showToast('通知權限：' + perm);
    if (perm === 'granted') {
      await ensureWebPushSubscribed(false);
    }
  });

  if ('serviceWorker' in navigator) {
    navigator.serviceWorker.addEventListener('message', (event) => {
      const data = event.data;
      if (data && data.type === 'open_chat' && data.chat_id) {
        const chat = state.chats.get(data.chat_id);
        if (chat) {
          openChat(chat.chat_id, chat.platform, chat.title, chat.chat_type, chat.avatar_url);
        } else {
          openChat(data.chat_id, window.AnnaHubClient.extractPlatformCode(data.chat_id), data.chat_id, '', '');
        }
      }
    });
  }

  el.lightboxCloseBtn.addEventListener('click', () => el.lightboxModal.classList.add('hidden'));
  el.lightboxModal.addEventListener('click', (e) => {
    if (e.target === el.lightboxModal) el.lightboxModal.classList.add('hidden');
  });

  el.messagesScroll.addEventListener('scroll', () => {
    state.stickToBottom = isMessagesNearBottom();
  }, { passive: true });

  // Sidebar resizable width
  const SIDEBAR_WIDTH_KEY = 'anna_web_sidebar_width';
  const paneResizer = document.getElementById('pane-resizer');
  function applySidebarWidth(widthPx) {
    const clamped = Math.max(240, Math.min(560, Math.round(widthPx)));
    el.workspace.style.setProperty('--sidebar-width', clamped + 'px');
    return clamped;
  }
  try {
    const savedWidth = Number(localStorage.getItem(SIDEBAR_WIDTH_KEY));
    if (savedWidth >= 240 && savedWidth <= 560) {
      applySidebarWidth(savedWidth);
    }
  } catch {
    // ignore storage errors
  }
  if (paneResizer) {
    let dragging = false;
    paneResizer.addEventListener('pointerdown', (e) => {
      if (window.innerWidth < 768) return;
      dragging = true;
      paneResizer.classList.add('dragging');
      paneResizer.setPointerCapture(e.pointerId);
      e.preventDefault();
    });
    paneResizer.addEventListener('pointermove', (e) => {
      if (!dragging) return;
      const rect = el.workspace.getBoundingClientRect();
      applySidebarWidth(e.clientX - rect.left);
    });
    const endDrag = (e) => {
      if (!dragging) return;
      dragging = false;
      paneResizer.classList.remove('dragging');
      try {
        paneResizer.releasePointerCapture(e.pointerId);
      } catch {
        // ignore release errors
      }
      const rect = el.workspace.getBoundingClientRect();
      const finalWidth = applySidebarWidth(e.clientX - rect.left);
      try {
        localStorage.setItem(SIDEBAR_WIDTH_KEY, String(finalWidth));
      } catch {
        // ignore storage errors
      }
    };
    paneResizer.addEventListener('pointerup', endDrag);
    paneResizer.addEventListener('pointercancel', endDrag);
    paneResizer.addEventListener('dblclick', () => {
      const resetWidth = applySidebarWidth(340);
      try {
        localStorage.setItem(SIDEBAR_WIDTH_KEY, String(resetWidth));
      } catch {
        // ignore storage errors
      }
    });
  }

  // Boot
  if ('serviceWorker' in navigator) {
    navigator.serviceWorker.register('/web/sw.js', { scope: '/web/' }).catch(() => {});
  }

  const stored = client.getStoredConfig();
  if (el.loginProtocol) el.loginProtocol.value = activeProtocol;
  el.loginServerUrl.value = stored.serverUrl;
  el.loginToken.value = stored.token;
  if (stored.token || stored.serverUrl) {
    performLogin(stored.serverUrl, stored.token, true, activeProtocol);
  }
})();
