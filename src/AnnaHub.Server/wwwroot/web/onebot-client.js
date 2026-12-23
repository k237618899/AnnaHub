(function () {
  'use strict';

  const KEY_URL = 'anna_web_server_url';
  const KEY_TOKEN = 'anna_web_token';
  const KEY_PROTOCOL = 'anna_web_protocol';

  class OneBot11WebClient {
    constructor(options) {
      options = options || {};
      this.onEvent = typeof options.onEvent === 'function' ? options.onEvent : function () {};
      this.onStatusChange = typeof options.onStatusChange === 'function' ? options.onStatusChange : function () {};

      this.ws = null;
      this.origin = '';
      this.wsUrlBase = '';
      this.token = '';
      this.selfId = '';
      this.selfName = '';
      this.connected = false;
      this.manualClose = false;
      this.reconnectAttempts = 0;
      this.reconnectTimer = null;
      this.nextEcho = 1;
      this.pending = new Map();
      this.friendMap = new Map();
      this.groupMap = new Map();
    }

    getStoredConfig() {
      try {
        return {
          protocol: localStorage.getItem(KEY_PROTOCOL) || 'onebot11',
          serverUrl: localStorage.getItem(KEY_URL) || '',
          token: localStorage.getItem(KEY_TOKEN) || ''
        };
      } catch {
        return { protocol: 'onebot11', serverUrl: '', token: '' };
      }
    }

    saveConfig(cfg) {
      try {
        localStorage.setItem(KEY_PROTOCOL, 'onebot11');
        localStorage.setItem(KEY_URL, (cfg && cfg.serverUrl ? cfg.serverUrl : '').trim());
        localStorage.setItem(KEY_TOKEN, (cfg && cfg.token ? cfg.token : '').trim());
      } catch {
        // ignore
      }
    }

    clearConfig() {
      try {
        localStorage.removeItem(KEY_URL);
        localStorage.removeItem(KEY_TOKEN);
        localStorage.removeItem(KEY_PROTOCOL);
      } catch {
        // ignore
      }
    }

    static normalizeWsUrl(rawUrl) {
      const trimmed = (rawUrl || '').trim();
      if (!trimmed) {
        throw new Error('請輸入 OneBot 11 WebSocket 位址（例如 ws://127.0.0.1:3001）');
      }
      let normalized = trimmed;
      if (/^http:\/\//i.test(normalized)) normalized = 'ws://' + normalized.slice(7);
      else if (/^https:\/\//i.test(normalized)) normalized = 'wss://' + normalized.slice(8);
      else if (!/^wss?:\/\//i.test(normalized)) {
        normalized = (window.location.protocol === 'https:' ? 'wss://' : 'ws://') + normalized;
      }

      const parsed = new URL(normalized);
      return {
        wsUrlBase: parsed.toString().replace(/\/+$/, ''),
        origin: parsed.origin
      };
    }

    connect(cfg) {
      this.disconnect();
      this.manualClose = false;
      this.reconnectAttempts = 0;

      let norm;
      try {
        norm = OneBot11WebClient.normalizeWsUrl(cfg && cfg.serverUrl);
      } catch (err) {
        return Promise.reject(err);
      }

      if (window.location.protocol === 'https:' && /^ws:\/\//i.test(norm.wsUrlBase)) {
        return Promise.reject(new Error('HTTPS 頁面無法直連明文 ws:// OneBot 11（請改用 wss:// 或透過 AnnaHub 連線）'));
      }

      this.wsUrlBase = norm.wsUrlBase;
      this.origin = norm.origin;
      this.token = (cfg && cfg.token ? cfg.token : '').trim();

      return this._openSocket(true);
    }

    _openSocket(isInitial) {
      return new Promise((resolve, reject) => {
        if (this.manualClose) {
          reject(new Error('Connection cancelled'));
          return;
        }

        let settled = false;
        const finishResolve = () => { if (!settled) { settled = true; resolve(); } };
        const finishReject = (err) => { if (!settled) { settled = true; reject(err); } };

        this.onStatusChange(isInitial ? 'connecting' : 'reconnecting');

        let url = this.wsUrlBase;
        if (this.token) {
          const sep = url.includes('?') ? '&' : '?';
          url += sep + 'access_token=' + encodeURIComponent(this.token);
        }

        let socket;
        try {
          socket = new WebSocket(url);
        } catch (err) {
          this.onStatusChange('error', err && err.message ? err.message : 'Invalid WS URL');
          finishReject(err);
          return;
        }

        this.ws = socket;

        socket.addEventListener('open', () => {
          if (this.ws !== socket) return;
          this.connected = true;
          this.reconnectAttempts = 0;
          this.onStatusChange('connected');
          finishResolve();
        });

        socket.addEventListener('message', (event) => {
          if (this.ws !== socket) return;
          this._handleRawMessage(event.data);
        });

        socket.addEventListener('error', () => {
          if (this.ws !== socket) return;
          if (!this.connected && isInitial) {
            finishReject(new Error('無法連線至 OneBot 11（請檢查 WS 位址與權杖）'));
          }
        });

        socket.addEventListener('close', (event) => {
          if (this.ws !== socket) return;
          this.ws = null;
          this.connected = false;
          this._rejectAllPending(new Error('WebSocket closed'));

          if (this.manualClose) {
            this.onStatusChange('disconnected');
            finishReject(new Error('Disconnected'));
            return;
          }

          if (!settled) {
            finishReject(new Error('連線中斷（代碼 ' + (event ? event.code : 'unknown') + '）'));
          }
          this._scheduleReconnect();
        });
      });
    }

    _scheduleReconnect() {
      if (this.manualClose || this.reconnectTimer) return;
      const delaySec = Math.min(15, Math.pow(2, Math.min(this.reconnectAttempts, 4)));
      this.reconnectAttempts += 1;
      this.onStatusChange('reconnecting', delaySec + ' 秒後重新連線...');
      this.reconnectTimer = setTimeout(() => {
        this.reconnectTimer = null;
        if (!this.manualClose) this._openSocket(false).catch(() => {});
      }, delaySec * 1000);
    }

    disconnect() {
      this.manualClose = true;
      if (this.reconnectTimer) {
        clearTimeout(this.reconnectTimer);
        this.reconnectTimer = null;
      }
      if (this.ws) {
        try { this.ws.close(1000, 'Client disconnect'); } catch { /* ignore */ }
        this.ws = null;
      }
      this.connected = false;
      this._rejectAllPending(new Error('Disconnected'));
      this.onStatusChange('disconnected');
    }

    _rejectAllPending(err) {
      for (const [, entry] of this.pending) {
        clearTimeout(entry.timer);
        entry.reject(err);
      }
      this.pending.clear();
    }

    _rawCall(action, params, timeoutMs) {
      const effectiveTimeout = typeof timeoutMs === 'number' && timeoutMs > 0 ? timeoutMs : 25000;
      if (!this.ws || this.ws.readyState !== WebSocket.OPEN) {
        return Promise.reject(new Error('OneBot 11 WebSocket 尚未連線'));
      }

      const echo = 'ob11_' + (this.nextEcho++) + '_' + Date.now();
      return new Promise((resolve, reject) => {
        const timer = setTimeout(() => {
          if (this.pending.has(echo)) {
            this.pending.delete(echo);
            reject(new Error('請求逾時：' + action));
          }
        }, effectiveTimeout);

        this.pending.set(echo, { resolve, reject, timer });
        try {
          this.ws.send(JSON.stringify({ action, params: params || {}, echo }));
        } catch (err) {
          this.pending.delete(echo);
          clearTimeout(timer);
          reject(err);
        }
      });
    }

    _handleRawMessage(raw) {
      if (typeof raw !== 'string') return;
      let msg;
      try { msg = JSON.parse(raw); } catch { return; }
      if (!msg || typeof msg !== 'object') return;

      if (msg.echo !== undefined && this.pending.has(String(msg.echo))) {
        const echo = String(msg.echo);
        const entry = this.pending.get(echo);
        this.pending.delete(echo);
        clearTimeout(entry.timer);
        if (msg.status === 'ok' || msg.retcode === 0) {
          entry.resolve(msg.data);
        } else {
          entry.reject(new Error(msg.wording || msg.msg || ('OneBot11 error ' + msg.retcode)));
        }
        return;
      }

      if (msg.post_type === 'message' || msg.post_type === 'message_sent') {
        const dto = this._mapMessage(msg);
        if (dto) this.onEvent({ event: 'message.created', platform: 'qq', timestamp: dto.timestamp, data: dto });
        return;
      }

      if (msg.post_type === 'notice' && (msg.notice_type === 'group_recall' || msg.notice_type === 'friend_recall')) {
        const isGroup = msg.notice_type === 'group_recall';
        const chatId = isGroup ? 'qq:group:' + msg.group_id : 'qq:private:' + msg.user_id;
        this.onEvent({
          event: 'message.recalled',
          platform: 'qq',
          timestamp: Date.now(),
          data: { chat_id: chatId, message_id: 'qq:' + msg.message_id }
        });
      }
    }

    _qqAvatar(uin) {
      const id = String(uin || '').replace(/^qq:(private:)?/i, '');
      return /^\d{4,15}$/.test(id) ? 'https://q1.qlogo.cn/g?b=qq&nk=' + id + '&s=100' : '';
    }

    _groupAvatar(gid) {
      const id = String(gid || '').replace(/^qq:group:/i, '');
      return /^\d{4,15}$/.test(id) ? 'https://p.qlogo.cn/gh/' + id + '/' + id + '/100/' : '';
    }

    _parseChatId(chatId) {
      const raw = String(chatId || '');
      if (raw.startsWith('qq:group:')) return { isGroup: true, id: raw.slice(9) };
      if (raw.startsWith('qq:private:')) return { isGroup: false, id: raw.slice(11) };
      if (raw.startsWith('qq:')) return { isGroup: false, id: raw.slice(3) };
      return { isGroup: false, id: raw };
    }

    _mapSegments(obSegs) {
      if (typeof obSegs === 'string') return [{ type: 'text', text: obSegs }];
      if (!Array.isArray(obSegs)) return [];
      const out = [];
      for (const s of obSegs) {
        if (!s || !s.type) continue;
        const d = s.data || {};
        if (s.type === 'text') out.push({ type: 'text', text: String(d.text || '') });
        else if (s.type === 'image') out.push({ type: 'image', url: d.url || d.file || '', file_id: d.file || '' });
        else if (s.type === 'record') out.push({ type: 'audio', url: d.url || d.file || '', file_id: d.file || '' });
        else if (s.type === 'video') out.push({ type: 'video', url: d.url || d.file || '', file_id: d.file || '' });
        else if (s.type === 'file') out.push({ type: 'file', url: d.url || '', file_name: d.name || d.file || 'file', file_id: d.file || '' });
        else if (s.type === 'reply') out.push({ type: 'reply', target_id: 'qq:' + (d.id || '') });
        else if (s.type === 'at') out.push({ type: 'text', text: '@' + (d.name || d.qq || '') + ' ' });
        else if (s.type === 'face') out.push({ type: 'text', text: '[Face:' + (d.id || '') + ']' });
        else if (s.type === 'forward') out.push({ type: 'forward', text: '[聊天記錄]' });
      }
      return out;
    }

    _toObSegments(hubSegs, replyToId) {
      const out = [];
      if (replyToId) {
        const cleanReply = String(replyToId).replace(/^qq:/i, '');
        if (/^\d+$/.test(cleanReply)) out.push({ type: 'reply', data: { id: cleanReply } });
      }
      for (const s of hubSegs || []) {
        if (!s) continue;
        if (s.type === 'text') out.push({ type: 'text', data: { text: s.text || '' } });
        else if (s.type === 'image') out.push({ type: 'image', data: { file: s.url || s.file_id || '' } });
        else if (s.type === 'audio') out.push({ type: 'record', data: { file: s.url || s.file_id || '' } });
        else if (s.type === 'video') out.push({ type: 'video', data: { file: s.url || s.file_id || '' } });
        else if (s.type === 'reply') out.push({ type: 'reply', data: { id: String(s.target_id || '').replace(/^qq:/i, '') } });
      }
      return out;
    }

    _mapMessage(m) {
      if (!m || typeof m !== 'object') return null;
      const isGroup = m.message_type === 'group' || (m.group_id !== undefined && m.group_id !== null && String(m.group_id) !== '' && String(m.group_id) !== '0');
      const peerId = isGroup ? String(m.group_id) : String(m.user_id || m.target_id || '');
      const senderUin = String((m.sender && m.sender.user_id) || m.user_id || '');
      const isOut = m.post_type === 'message_sent' || (this.selfId && senderUin === this.selfId);
      const senderName = (m.sender && (m.sender.card || m.sender.nickname)) || this.friendMap.get(senderUin) || senderUin;
      const ts = m.time ? (m.time > 1e12 ? m.time : m.time * 1000) : Date.now();
      return {
        platform: 'qq',
        chat_id: isGroup ? 'qq:group:' + peerId : 'qq:private:' + peerId,
        message_id: 'qq:' + (m.message_id || ''),
        sender_id: 'qq:private:' + senderUin,
        sender_name: senderName,
        sender_avatar_url: this._qqAvatar(senderUin),
        timestamp: ts,
        is_outgoing: !!isOut,
        is_recalled: false,
        segments: this._mapSegments(m.message || m.segments)
      };
    }

    async call(action, platform, params, timeoutMs) {
      params = params || {};

      if (action === 'platforms.list' || action === 'hub.platforms') {
        const info = await this._rawCall('get_login_info', {}, timeoutMs);
        this.selfId = String((info && info.user_id) || '');
        this.selfName = String((info && info.nickname) || this.selfId);
        return [{
          platform: 'qq',
          display_name: 'QQ (OneBot 11)',
          connected: this.connected,
          self_id: 'qq:private:' + this.selfId,
          self_name: this.selfName,
          avatar_url: this._qqAvatar(this.selfId)
        }];
      }

      if (action === 'contacts.list' || action === 'contact.list') {
        const list = await this._rawCall('get_friend_list', {}, timeoutMs).catch(() => []);
        const out = [];
        this.friendMap.clear();
        for (const u of Array.isArray(list) ? list : []) {
          const uid = String(u.user_id || '');
          const name = u.remark || u.nickname || uid;
          this.friendMap.set(uid, name);
          out.push({
            platform: 'qq',
            user_id: 'qq:private:' + uid,
            display_name: u.nickname || uid,
            remark: u.remark || '',
            avatar_url: this._qqAvatar(uid),
            category_name: 'Friends'
          });
        }
        return out;
      }

      if (action === 'groups.list' || action === 'group.list') {
        const list = await this._rawCall('get_group_list', {}, timeoutMs).catch(() => []);
        const out = [];
        this.groupMap.clear();
        for (const g of Array.isArray(list) ? list : []) {
          const gid = String(g.group_id || '');
          const name = g.group_name || gid;
          this.groupMap.set(gid, name);
          out.push({
            platform: 'qq',
            group_id: 'qq:group:' + gid,
            name,
            avatar_url: this._groupAvatar(gid),
            member_count: g.member_count || 0
          });
        }
        return out;
      }

      if (action === 'chats.list' || action === 'chat.list') {
        const items = [];
        try {
          const recents = await this._rawCall('get_recent_contact', { count: params.limit || 50 }, timeoutMs);
          for (const r of Array.isArray(recents) ? recents : []) {
            const isGroup = r.chatType === 2 || r.peerType === 2 || String(r.peerUin || '').length < 6;
            const pid = String(r.peerUin || r.user_id || r.group_id || '');
            if (!pid) continue;
            const chatId = isGroup ? 'qq:group:' + pid : 'qq:private:' + pid;
            const title = r.peerName || (isGroup ? this.groupMap.get(pid) : this.friendMap.get(pid)) || pid;
            const ts = r.msgTime ? (r.msgTime > 1e12 ? r.msgTime : r.msgTime * 1000) : 0;
            items.push({
              platform: 'qq',
              chat_id: chatId,
              chat_type: isGroup ? 'group' : 'private',
              title,
              avatar_url: isGroup ? this._groupAvatar(pid) : this._qqAvatar(pid),
              last_message_preview: '',
              last_message_time: ts,
              unread_count: r.unreadCnt || 0,
              is_pinned: false,
              is_muted: false
            });
          }
        } catch {
          // Fallback: build list from cached friends/groups
          for (const [gid, name] of this.groupMap) {
            items.push({ platform: 'qq', chat_id: 'qq:group:' + gid, chat_type: 'group', title: name, avatar_url: this._groupAvatar(gid), last_message_preview: '', last_message_time: 0, unread_count: 0 });
          }
          for (const [uid, name] of this.friendMap) {
            items.push({ platform: 'qq', chat_id: 'qq:private:' + uid, chat_type: 'private', title: name, avatar_url: this._qqAvatar(uid), last_message_preview: '', last_message_time: 0, unread_count: 0 });
          }
        }
        return { items, has_more: false, next_cursor: null };
      }

      if (action === 'messages.history' || action === 'message.history') {
        const target = this._parseChatId(params.chat_id);
        const count = params.limit || 20;
        const reqParams = { count };
        if (target.isGroup) reqParams.group_id = Number(target.id) || target.id;
        else reqParams.user_id = Number(target.id) || target.id;
        if (params.cursor) reqParams.message_seq = Number(params.cursor) || params.cursor;

        const api = target.isGroup ? 'get_group_msg_history' : 'get_friend_msg_history';
        const data = await this._rawCall(api, reqParams, timeoutMs);
        const rawMsgs = (data && Array.isArray(data.messages)) ? data.messages : (Array.isArray(data) ? data : []);
        const items = rawMsgs.map((m) => this._mapMessage(m)).filter(Boolean);
        const oldestSeq = rawMsgs.length > 0 ? (rawMsgs[0].message_seq || rawMsgs[0].message_id || null) : null;
        return {
          items,
          has_more: rawMsgs.length >= count && oldestSeq !== null,
          next_cursor: oldestSeq !== null ? String(oldestSeq) : null
        };
      }

      if (action === 'messages.send' || action === 'message.send') {
        const target = this._parseChatId(params.chat_id);
        const obSegs = this._toObSegments(params.segments, params.reply_to_message_id);
        const api = target.isGroup ? 'send_group_msg' : 'send_private_msg';
        const reqParams = { message: obSegs };
        if (target.isGroup) reqParams.group_id = Number(target.id) || target.id;
        else reqParams.user_id = Number(target.id) || target.id;

        const res = await this._rawCall(api, reqParams, timeoutMs);
        const msgId = res && res.message_id ? 'qq:' + res.message_id : 'local_' + Date.now();
        return {
          platform: 'qq',
          chat_id: params.chat_id,
          message_id: msgId,
          sender_id: 'qq:private:' + this.selfId,
          sender_name: this.selfName,
          sender_avatar_url: this._qqAvatar(this.selfId),
          timestamp: Date.now(),
          is_outgoing: true,
          is_recalled: false,
          segments: params.segments || []
        };
      }

      if (action === 'messages.recall' || action === 'message.recall') {
        const cleanId = String(params.message_id || '').replace(/^qq:/i, '');
        await this._rawCall('delete_msg', { message_id: Number(cleanId) || cleanId }, timeoutMs);
        return true;
      }

      if (action === 'messages.get' || action === 'message.get') {
        const cleanId = String(params.message_id || '').replace(/^qq:/i, '');
        const m = await this._rawCall('get_msg', { message_id: Number(cleanId) || cleanId }, timeoutMs);
        return this._mapMessage(m);
      }

      if (action === 'stickers.list' || action === 'sticker.list') {
        const data = await this._rawCall('fetch_custom_face', { count: params.count || 48 }, timeoutMs).catch(() => []);
        if (!Array.isArray(data)) return [];
        return data.map((item) => (typeof item === 'string' ? item : (item && item.url) || '')).filter(Boolean);
      }

      if (action === 'chats.mark_read' || action === 'chats.pin' || action === 'chats.mute') {
        return true;
      }

      return null;
    }

    uploadMedia(blob, fileName, mimeType) {
      return new Promise((resolve, reject) => {
        const reader = new FileReader();
        reader.onload = () => {
          const result = String(reader.result || '');
          const comma = result.indexOf(',');
          const b64 = comma >= 0 ? result.slice(comma + 1) : result;
          resolve({ media_id: fileName || 'upload', url: 'base64://' + b64 });
        };
        reader.onerror = () => reject(new Error('讀取檔案失敗'));
        reader.readAsDataURL(blob);
      });
    }

    resolveMediaUrl(rawUrl) {
      if (!rawUrl || typeof rawUrl !== 'string') return '';
      const trimmed = rawUrl.trim();
      if (!trimmed) return '';
      if (trimmed.startsWith('base64://')) {
        return 'data:application/octet-stream;base64,' + trimmed.slice(9);
      }
      if (/^(https?:\/\/|blob:|data:image\/|data:audio\/|data:video\/)/i.test(trimmed)) {
        return trimmed;
      }
      return '';
    }
  }

  window.OneBot11WebClient = OneBot11WebClient;
})();
