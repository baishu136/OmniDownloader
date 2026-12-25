(() => {
  if (window.__omniVideoObserverInstalled) return;
  window.__omniVideoObserverInstalled = true;
  const target = String(window.__omniCaptureId || '');
  const unavailableReasons = new Set([
    'status_audit_not_pass', 'status_deleted', 'not_exist', 'delete', 'deleted',
    'status_self_see', 'status_reviewing', 'status_private', 'private', 'filter_delete'
  ]);

  // 在抖音 Slardar / bdms 覆写原型之前预先固化原生原型方法与属性描述符
  const origAddEventListener = EventTarget.prototype.addEventListener;
  const origXhrOpen = XMLHttpRequest.prototype.open;
  const rtDesc = Object.getOwnPropertyDescriptor(XMLHttpRequest.prototype, 'responseText');
  const rDesc = Object.getOwnPropertyDescriptor(XMLHttpRequest.prototype, 'response');
  const rUrlDesc = Object.getOwnPropertyDescriptor(XMLHttpRequest.prototype, 'responseURL');
  const origFetch = window.fetch;
  const origRespClone = typeof Response !== 'undefined' ? Response.prototype.clone : null;
  const origRespText = typeof Response !== 'undefined' ? Response.prototype.text : null;

  const bridge = () => (window.__omniBridge && typeof window.__omniBridge.onDetailJson === 'function')
    ? window.__omniBridge : null;

  const playable = video => video && [video, ...(video.bit_rate || video.bitRateList || [])].some(variant =>
    Object.entries(variant || {}).some(([key, address]) => /^(play_addr|playAddr)/.test(key) && Array.isArray(address?.url_list || address?.urlList) &&
      (address.url_list || address.urlList).some(url => typeof url === 'string' && /^https?:\/\//.test(url))));

  const emitUnavailable = reason => {
    if (!reason || !unavailableReasons.has(reason)) return;
    window.__omniUnavailableReason = reason;
    try { bridge()?.onUnavailable(reason); } catch (_) {}
  };

  const recordTargetItem = (item, fromDetailApi) => {
    if (!item || typeof item !== 'object') return false;
    if (String(item.aweme_id || item.awemeId || '') !== target || !playable(item.video)) return false;
    const entry = {
      aweme_id: target,
      desc: item.desc,
      author: { nickname: item.author?.nickname || '' },
      video: item.video,
      duration: item.duration
    };
    const items = Array.isArray(window.__omniCapturedVideos) ? window.__omniCapturedVideos.slice() : [];
    const signature = JSON.stringify(entry.video);
    const isNew = !items.some(old => JSON.stringify(old.video) === signature);
    if (isNew) {
      items.push(entry);
      window.__omniCapturedVideos = items.slice(-16);
      window.__omniCapturedVideo = items[0];
    }
    if (isNew || fromDetailApi) {
      try {
        const payload = JSON.stringify(entry);
        if (payload.length <= 4194304) bridge()?.onDetailJson(payload, Boolean(fromDetailApi));
      } catch (_) {}
    }
    return true;
  };

  const checkUnavailableNode = item => {
    if (!item || typeof item !== 'object') return;
    if (item.filter_detail && typeof item.filter_detail === 'object') {
      const fd = item.filter_detail;
      const aid = String(fd.aweme_id || fd.awemeId || '');
      const reason = String(fd.filter_reason || '').trim();
      if (reason && (!aid || aid === target)) emitUnavailable(reason);
    }
    if (Array.isArray(item.filter_list)) {
      for (const entry of item.filter_list) {
        if (entry && typeof entry === 'object') {
          const aid = String(entry.aweme_id || entry.awemeId || '');
          const reason = String(entry.filter_reason || '').trim();
          if (reason && (!aid || aid === target)) emitUnavailable(reason);
        }
      }
    }
  };

  const keep = (value, fromDetailApi = false) => {
    if (!value || typeof value !== 'object') return;
    // 优先 O(1) 直取 aweme/detail 顶层结构，避免被大对象深度遍历上限截断
    checkUnavailableNode(value);
    if (value.aweme_detail && typeof value.aweme_detail === 'object') {
      if (recordTargetItem(value.aweme_detail, fromDetailApi)) return;
    }
    let visited = 0;
    const seen = new WeakSet();
    const walk = (item, depth = 0) => {
      if (!item || typeof item !== 'object' || depth > 25 || ++visited > 8192 || seen.has(item)) return;
      seen.add(item);
      checkUnavailableNode(item);
      if (recordTargetItem(item, fromDetailApi)) return;
      for (const child of Object.values(item)) walk(child, depth + 1);
    };
    walk(value);
  };

  const parseUrl = value => {
    try {
      const raw = typeof value === 'string' ? value : (value?.url || String(value || ''));
      return new URL(raw, location.href);
    } catch (_) { return null; }
  };

  const allowed = value => {
    const url = parseUrl(value);
    if (!url) return false;
    const host = url.hostname.toLowerCase();
    return (host === 'douyin.com' || host.endsWith('.douyin.com')) && url.pathname.startsWith('/aweme/v1/');
  };

  const isDetailApi = value => {
    const url = parseUrl(value);
    return Boolean(url && url.pathname.includes('/aweme/v1/web/aweme/detail'));
  };

  const ingestText = (text, fromDetailApi) => {
    if (!text || typeof text !== 'string' || text.length > 4194304) return false;
    const trimmed = text.trimStart();
    if (!trimmed.startsWith('{') && !trimmed.startsWith('[')) return false;
    try {
      keep(JSON.parse(trimmed), fromDetailApi);
      return true;
    } catch (_) {
      return false;
    }
  };

  const inspectXhr = (xhr, fallbackUrl) => {
    if (!xhr || xhr.__omniParsed) return;
    const respUrl = (() => {
      try { return (rUrlDesc?.get ? rUrlDesc.get.call(xhr) : xhr.responseURL) || fallbackUrl || ''; }
      catch (_) { return fallbackUrl || ''; }
    })();
    if (!allowed(respUrl)) return;
    const detailHit = isDetailApi(respUrl);
    try {
      const rt = xhr.responseType;
      if (rt === '' || rt === 'text') {
        const text = rtDesc?.get ? rtDesc.get.call(xhr) : xhr.responseText;
        if (ingestText(text, detailHit)) xhr.__omniParsed = true;
      } else if (rt === 'json') {
        const val = rDesc?.get ? rDesc.get.call(xhr) : xhr.response;
        if (val && typeof val === 'object') {
          keep(val, detailHit);
          xhr.__omniParsed = true;
        }
      } else if (rt === 'arraybuffer') {
        const buf = rDesc?.get ? rDesc.get.call(xhr) : xhr.response;
        if (buf && buf.byteLength <= 4194304) {
          const text = new TextDecoder('utf-8').decode(buf);
          if (ingestText(text, detailHit)) xhr.__omniParsed = true;
        }
      }
    } catch (_) {}
  };

  // 1) fetch 拦截（使用预先固化的原生 clone/text 方法）
  if (origFetch) {
    window.fetch = function(...args) {
      const promise = origFetch.apply(this, args);
      const reqRef = args[0];
      if (allowed(reqRef)) {
        const detailHit = isDetailApi(reqRef);
        promise.then(response => {
          if (!response || !response.ok) return;
          const len = Number(response.headers?.get?.('Content-Length') || 0);
          if (len > 4194304) return;
          const finalDetail = detailHit || isDetailApi(response.url);
          const cloned = origRespClone ? origRespClone.call(response) : response.clone();
          const textPromise = origRespText ? origRespText.call(cloned) : cloned.text();
          textPromise.then(text => ingestText(text, finalDetail)).catch(() => {});
        }).catch(() => {});
      }
      return promise;
    };
  }

  // 2) XHR 拦截：使用原生 EventTarget.prototype.addEventListener('loadend') 绕过 Slardar 对实例 addEventListener 的改写
  XMLHttpRequest.prototype.open = function(method, url, ...rest) {
    const reqUrl = String(url || '');
    if (allowed(reqUrl)) {
      this.__omniWatchUrl = reqUrl;
      try {
        origAddEventListener.call(this, 'loadend', () => inspectXhr(this, reqUrl), { once: true });
      } catch (_) {}
    }
    return origXhrOpen.call(this, method, url, ...rest);
  };

  // 3) 纵深兜底：在 responseText / response 原型 getter 上旁路观测，即使 open 被后续脚本替换仍可截获
  if (rtDesc && rtDesc.get && rtDesc.configurable) {
    const origGetText = rtDesc.get;
    Object.defineProperty(XMLHttpRequest.prototype, 'responseText', {
      configurable: true,
      enumerable: rtDesc.enumerable,
      get: function() {
        const val = origGetText.call(this);
        if (!this.__omniParsed && typeof val === 'string' && val.length > 32) {
          const respUrl = (() => {
            try { return (rUrlDesc?.get ? rUrlDesc.get.call(this) : this.responseURL) || this.__omniWatchUrl || ''; }
            catch (_) { return this.__omniWatchUrl || ''; }
          })();
          if (allowed(respUrl) && ingestText(val, isDetailApi(respUrl))) {
            this.__omniParsed = true;
          }
        }
        return val;
      }
    });
  }
  if (rDesc && rDesc.get && rDesc.configurable) {
    const origGetResp = rDesc.get;
    Object.defineProperty(XMLHttpRequest.prototype, 'response', {
      configurable: true,
      enumerable: rDesc.enumerable,
      get: function() {
        const val = origGetResp.call(this);
        if (!this.__omniParsed && val != null) {
          const respUrl = (() => {
            try { return (rUrlDesc?.get ? rUrlDesc.get.call(this) : this.responseURL) || this.__omniWatchUrl || ''; }
            catch (_) { return this.__omniWatchUrl || ''; }
          })();
          if (allowed(respUrl)) {
            const detailHit = isDetailApi(respUrl);
            if (typeof val === 'string') {
              if (ingestText(val, detailHit)) this.__omniParsed = true;
            } else if (typeof val === 'object' && !(val instanceof ArrayBuffer)) {
              keep(val, detailHit);
              this.__omniParsed = true;
            }
          }
        }
        return val;
      }
    });
  }

  keep(window._ROUTER_DATA, false);
  keep(window.__INITIAL_STATE__, false);
})();
