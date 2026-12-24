/**
 * OmniDownloader 跨端 JS 插件标准桥接引导脚本 (OmniBridge v1)
 *
 * 兼容运行时：
 * - iOS: JavaScriptCore (JSContext)
 * - Android: QuickJS (libqjs.so)
 * - Windows: Deno / Node.js / QuickJS
 *
 * 宿主向全局注入 `__omni_host_call(op, payloadJson)` 同步桥接函数后，
 * 本引导层对外提供统一的 `omni` API 并调度插件导出的生命周期钩子：
 *   beforeAnalyze(ctx) / extractVideo(ctx) / extractImages(ctx) /
 *   extractProfile(ctx) / transformFormats(ctx) / beforeDownload(ctx)
 */
(function (root) {
  'use strict';

  function callHost(op, payload) {
    if (typeof root.__omni_host_call !== 'function') {
      throw new Error('[PLUGIN_ERROR] 宿主桥接函数 __omni_host_call 未注入');
    }
    var raw = root.__omni_host_call(op, JSON.stringify(payload || {}));
    if (typeof raw === 'string') {
      var parsed = JSON.parse(raw);
      if (parsed && parsed.ok === false) {
        var code = parsed.code ? '[' + parsed.code + '] ' : '';
        throw new Error(code + (parsed.error || 'Host bridge error'));
      }
      return parsed && Object.prototype.hasOwnProperty.call(parsed, 'data') ? parsed.data : parsed;
    }
    return raw;
  }

  function matchAllRegex(text, pattern, flags) {
    var re = new RegExp(pattern, flags || 'g');
    var out = [];
    var m;
    var guard = 0;
    while ((m = re.exec(String(text || ''))) !== null && guard < 500) {
      guard += 1;
      out.push(m.slice(0));
      if (!re.global) break;
      if (m.index === re.lastIndex) re.lastIndex += 1;
    }
    return out;
  }

  function decodeHtmlEntities(str) {
    return String(str || '')
      .replace(/&amp;/g, '&')
      .replace(/&lt;/g, '<')
      .replace(/&gt;/g, '>')
      .replace(/&quot;/g, '"')
      .replace(/&#39;/g, "'");
  }

  function extractMetaTag(htmlText, nameOrProp) {
    var escaped = String(nameOrProp || '').replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
    var re1 = new RegExp('<meta[^>]+(?:property|name)=["\']' + escaped + '["\'][^>]+content=["\']([^"\']+)["\']', 'i');
    var re2 = new RegExp('<meta[^>]+content=["\']([^"\']+)["\'][^>]+(?:property|name)=["\']' + escaped + '["\']', 'i');
    var m = re1.exec(htmlText) || re2.exec(htmlText);
    return m ? decodeHtmlEntities(m[1]) : '';
  }

  function getByPath(obj, dotPath) {
    if (!obj || !dotPath) return undefined;
    var parts = String(dotPath).split('.');
    var cur = obj;
    for (var i = 0; i < parts.length; i++) {
      if (cur == null) return undefined;
      cur = cur[parts[i]];
    }
    return cur;
  }

  var omni = {
    version: 1,
    http: {
      request: function (opts) {
        return callHost('http.request', opts || {});
      },
      get: function (url, headers) {
        return callHost('http.request', { method: 'GET', url: url, headers: headers || {} });
      },
      post: function (url, body, headers) {
        return callHost('http.request', { method: 'POST', url: url, body: body || '', headers: headers || {} });
      },
      getJson: function (url, headers) {
        var res = callHost('http.request', { method: 'GET', url: url, headers: headers || {} });
        return typeof res.body === 'string' ? JSON.parse(res.body) : res.body;
      }
    },
    url: {
      parse: function (rawUrl) {
        return callHost('url.parse', { url: String(rawUrl || '') });
      }
    },
    html: {
      meta: extractMetaTag,
      decode: decodeHtmlEntities,
      regexAll: matchAllRegex
    },
    json: {
      get: getByPath
    },
    crypto: {
      sha256: function (text) {
        return callHost('crypto.sha256', { text: String(text || '') });
      },
      md5: function (text) {
        return callHost('crypto.md5', { text: String(text || '') });
      }
    },
    log: {
      info: function (msg) {
        try { callHost('log', { level: 'info', message: String(msg || '') }); } catch (_) {}
      },
      warn: function (msg) {
        try { callHost('log', { level: 'warn', message: String(msg || '') }); } catch (_) {}
      }
    }
  };

  root.omni = omni;

  root.__omni_invoke_plugin = function (hookName, contextJson) {
    var ctx = typeof contextJson === 'string' ? JSON.parse(contextJson) : (contextJson || {});
    omni.config = ctx.config || {};
    omni.host = ctx.host || 'unknown';
    var plugin = root.OmniPlugin || (root.module && root.module.exports) || root.exports;
    if (!plugin || typeof plugin[hookName] !== 'function') {
      return JSON.stringify({ ok: true, skipped: true, result: null });
    }
    var result = plugin[hookName](ctx, omni);
    return JSON.stringify({ ok: true, skipped: false, result: result == null ? null : result });
  };
})(typeof globalThis !== 'undefined' ? globalThis : this);
