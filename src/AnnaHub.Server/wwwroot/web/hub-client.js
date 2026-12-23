(function () {
  'use strict';

  const KEY_URL = 'anna_web_server_url';
  const KEY_TOKEN = 'anna_web_token';

  const PLATFORM_META = {
    qq: { code: 'qq', label: 'QQ', short: 'QQ', color: '#0EA5E9' },
    telegram: { code: 'telegram', label: 'Telegram', short: 'TG', color: '#1D4ED8' },
    whatsapp: { code: 'whatsapp', label: 'WhatsApp', short: 'WA', color: '#16A34A' },
    teams: { code: 'teams', label: 'Teams', short: 'TMS', color: '#6D28D9' },
    line: { code: 'line', label: 'LINE', short: 'LINE', color: '#65A30D' }
  };

  class AnnaHubClient {
    constructor(options) {
      options = options || {};
      this.onEvent = typeof options.onEvent === 'function' ? options.onEvent : function () {};
      this.onStatusChange = typeof options.onStatusChange === 'function' ? options.onStatusChange : function () {};

      this.ws = null;
      this.origin = '';
      this.wsBase = '';
      this.token = '';
      this.connected = false;
      this.manualClose = false;
      this.reconnectAttempts = 0;
      this.reconnectTimer = null;
      this.nextRpcId = 1;
      this.pending = new Map();
    }

    getStoredConfig() {
      try {
        const serverUrl = localStorage.getItem(KEY_URL) || '';
        const token = localStorage.getItem(KEY_TOKEN) || '';
        return { serverUrl, token };
      } catch {
        return { serverUrl: '', token: '' };
      }
    }

    saveConfig(cfg) {
      try {
        localStorage.setItem(KEY_URL, (cfg && cfg.serverUrl ? cfg.serverUrl : '').trim());
        localStorage.setItem(KEY_TOKEN, (cfg && cfg.token ? cfg.token : '').trim());
      } catch {
        // ignore storage quota errors
      }
    }

    clearConfig() {
      try {
        localStorage.removeItem(KEY_URL);
        localStorage.removeItem(KEY_TOKEN);
      } catch {
        // ignore
      }
    }

    static normalizeServerOrigin(rawUrl) {
      const trimmed = (rawUrl || '').trim();
      if (!trimmed) {
        const origin = window.location.origin;
        const wsBase = origin.replace(/^https:/i, 'wss:').replace(/^http:/i, 'ws:');
        return { origin, wsBase };
      }

      let normalized = trimmed;
      if (/^ws:\/\//i.test(normalized)) {
        normalized = 'http://' + normalized.slice(5);
      } else if (/^wss:\/\//i.test(normalized)) {
        normalized = 'https://' + normalized.slice(6);
      } else if (!/^https?:\/\//i.test(normalized)) {
        const isHttps = window.location.protocol === 'https:';
        normalized = (isHttps ? 'https://' : 'http://') + normalized;
      }

      const parsed = new URL(normalized);
      const origin = parsed.origin;
      const wsBase = origin.replace(/^https:/i, 'wss:').replace(/^http:/i, 'ws:');
      return { origin, wsBase };
    }

    connect(cfg) {
      this.disconnect();
      this.manualClose = false;
      this.reconnectAttempts = 0;

      const { origin, wsBase } = AnnaHubClient.normalizeServerOrigin(cfg && cfg.serverUrl);
      this.origin = origin;
      this.wsBase = wsBase;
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
        const finishResolve = () => {
          if (!settled) {
            settled = true;
            resolve();
          }
        };
        const finishReject = (err) => {
          if (!settled) {
            settled = true;
            reject(err);
          }
        };

        this.onStatusChange(isInitial ? 'connecting' : 'reconnecting');

        let wsUrl = this.wsBase + '/ws';
        if (this.token) {
          wsUrl += '?access_token=' + encodeURIComponent(this.token);
        }

        let socket;
        try {
          socket = new WebSocket(wsUrl);
        } catch (err) {
          this.onStatusChange('error', err && err.message ? err.message : 'Invalid WebSocket URL');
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
            finishReject(new Error('無法連線至 AnnaHub（請檢查位址、權杖或 wss/http 設定）'));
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
            const reason = event && event.code === 1006
              ? '連線被拒絕或無法連線（請確認權杖與伺服器狀態）'
              : '連線中斷（代碼 ' + (event ? event.code : 'unknown') + '）';
            finishReject(new Error(reason));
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
        if (!this.manualClose) {
          this._openSocket(false).catch(() => {});
        }
      }, delaySec * 1000);
    }

    disconnect() {
      this.manualClose = true;
      if (this.reconnectTimer) {
        clearTimeout(this.reconnectTimer);
        this.reconnectTimer = null;
      }
      if (this.ws) {
        try {
          this.ws.close(1000, 'Client disconnect');
        } catch {
          // ignore
        }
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

    _handleRawMessage(raw) {
      if (typeof raw !== 'string') return;
      let msg;
      try {
        msg = JSON.parse(raw);
      } catch {
        return;
      }
      if (!msg || typeof msg !== 'object') return;

      if (typeof msg.id === 'string' && this.pending.has(msg.id)) {
        const entry = this.pending.get(msg.id);
        this.pending.delete(msg.id);
        clearTimeout(entry.timer);
        if (msg.ok) {
          entry.resolve(msg.data);
        } else {
          entry.reject(new Error(msg.error || 'RPC failed'));
        }
        return;
      }

      if (typeof msg.event === 'string') {
        this.onEvent(msg);
      }
    }

    call(action, platform, params, timeoutMs) {
      const effectiveTimeout = typeof timeoutMs === 'number' && timeoutMs > 0 ? timeoutMs : 25000;
      if (!this.ws || this.ws.readyState !== WebSocket.OPEN) {
        return Promise.reject(new Error('WebSocket 尚未連線'));
      }

      const id = 'web_' + (this.nextRpcId++) + '_' + Date.now();
      const payload = {
        id,
        action,
        platform: platform || null,
        params: params || {}
      };

      return new Promise((resolve, reject) => {
        const timer = setTimeout(() => {
          if (this.pending.has(id)) {
            this.pending.delete(id);
            reject(new Error('請求逾時：' + action));
          }
        }, effectiveTimeout);

        this.pending.set(id, { resolve, reject, timer });
        try {
          this.ws.send(JSON.stringify(payload));
        } catch (err) {
          this.pending.delete(id);
          clearTimeout(timer);
          reject(err);
        }
      });
    }

    async uploadMedia(blob, fileName, mimeType) {
      if (!this.origin) {
        throw new Error('尚未設定 AnnaHub 位址');
      }
      const safeName = (fileName || 'upload.bin').trim();
      const form = new FormData();
      form.append('file', blob, safeName);

      const headers = {};
      if (this.token) {
        headers.Authorization = 'Bearer ' + this.token;
      }
      if (mimeType) {
        headers['X-Mime-Type'] = mimeType;
      }

      const resp = await fetch(this.origin + '/media/client-upload', {
        method: 'POST',
        headers,
        body: form,
        redirect: 'manual'
      });

      if (resp.type === 'opaqueredirect' || (resp.status >= 300 && resp.status < 400)) {
        throw new Error('伺服器發生重定向，已阻止上傳以保護權杖');
      }

      if (!resp.ok) {
        let errText = '上傳失敗 (' + resp.status + ')';
        try {
          const errJson = await resp.json();
          if (errJson && errJson.error) errText = errJson.error;
        } catch {
          // ignore
        }
        throw new Error(errText);
      }

      const data = await resp.json();
      if (!data || typeof data.url !== 'string' || !data.url) {
        throw new Error('上傳回應格式異常');
      }
      return data;
    }

    resolveMediaUrl(rawUrl) {
      if (!rawUrl || typeof rawUrl !== 'string') return '';
      const trimmed = rawUrl.trim();
      if (!trimmed) return '';
      if (trimmed.startsWith('blob:')) return trimmed;

      let fullUrl;
      if (trimmed.startsWith('/media/')) {
        fullUrl = (this.origin || window.location.origin) + trimmed;
      } else if (/^https?:\/\//i.test(trimmed)) {
        fullUrl = trimmed;
      } else {
        return '';
      }

      try {
        const parsed = new URL(fullUrl);
        if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') return '';
        const hubOrigin = this.origin || window.location.origin;
        if (this.token && parsed.origin === hubOrigin && parsed.pathname.startsWith('/media/')) {
          if (!parsed.searchParams.has('access_token')) {
            parsed.searchParams.set('access_token', this.token);
          }
        }
        return parsed.toString();
      } catch {
        return '';
      }
    }

    static extractPlatformCode(chatId) {
      if (!chatId || typeof chatId !== 'string') return '';
      const idx = chatId.indexOf(':');
      if (idx <= 0) return '';
      const prefix = chatId.slice(0, idx).toLowerCase();
      return Object.prototype.hasOwnProperty.call(PLATFORM_META, prefix) ? prefix : '';
    }

    static platformMeta(code) {
      const key = (code || '').toLowerCase();
      return PLATFORM_META[key] || { code: key, label: key || 'Other', short: (key || '?').toUpperCase(), color: '#6B5B95' };
    }

    static isGroupLike(chatType, chatId) {
      const t = (chatType || '').toLowerCase();
      if (t === 'group' || t === 'channel') return true;
      const id = (chatId || '').toLowerCase();
      return id.includes(':group:') || id.includes(':channel:') || id.endsWith('@g.us');
    }
  }

  window.AnnaHubClient = AnnaHubClient;
})();
