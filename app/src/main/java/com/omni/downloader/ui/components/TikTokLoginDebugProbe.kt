package com.omni.downloader.ui.components

import android.content.Context
import android.content.pm.ApplicationInfo
import java.net.URI

/**
 * 临时脱敏诊断探针（仅在 debuggable 构建 + TikTok 登录弹窗内激活，release 构建完全关闭）。
 * 仅记录阶段、HTTP 状态码、布尔标记与 TikTok error_code/description，绝不记录 token、cookie、邮箱、openid 或查询串。
 */
internal object TikTokLoginDebugProbe {
    const val PREFIX = "__OMNI_DIAG__ "
    val ORIGINS = setOf("https://www.tiktok.com", "https://*.tiktok.com")

    fun isEnabled(context: Context, platform: String): Boolean =
        platform == "TikTok" && (context.applicationInfo.flags and ApplicationInfo.FLAG_DEBUGGABLE) != 0

    /** 仅提取 scheme/host/path，彻底丢弃查询参数与 fragment。 */
    fun sanitizeUrl(raw: String?): String {
        if (raw.isNullOrBlank()) return ""
        return runCatching {
            val uri = URI(raw)
            val host = uri.host.orEmpty()
            val path = uri.path.orEmpty()
            if (host.isNotEmpty()) "$host$path" else uri.scheme.orEmpty()
        }.getOrElse {
            raw.substringBefore('?').substringBefore('#').take(80)
        }
    }

    /** 二次脱敏：抹除可能混入报错文案的令牌片段与长数字/邮箱。 */
    fun sanitizeText(raw: String?): String {
        if (raw.isNullOrBlank()) return ""
        return raw
            .replace(Regex("ya29\\.[A-Za-z0-9._-]+"), "<tok>")
            .replace(Regex("[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\\.[A-Za-z]{2,}"), "<email>")
            .replace(Regex("\\b[0-9]{10,}\\b"), "<id>")
            .replace(Regex("\\s+"), " ")
            .trim()
            .take(160)
    }

    val SCRIPT: String = """
        (function(){
          if (window.__omniTkDiag) return;
          window.__omniTkDiag = true;
          function emit(tag, data) {
            try { console.log('$PREFIX' + tag + ' ' + JSON.stringify(data || {})); } catch (e) {}
          }
          function safePath(raw) {
            try { var u = new URL(String(raw || ''), location.href); return u.host + u.pathname; }
            catch (e) { return String(raw || '').split('?')[0].split('#')[0].slice(0, 80); }
          }
          function safeStr(v, n) {
            return String(v == null ? '' : v)
              .replace(/ya29\.[A-Za-z0-9._-]+/g, '<tok>')
              .replace(/[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}/g, '<email>')
              .replace(/\b[0-9]{10,}\b/g, '<id>')
              .slice(0, n || 60);
          }
          function reportPassport(kind, url, status, text) {
            try {
              var j = JSON.parse(text || '{}');
              var d = j && j.data ? j.data : {};
              emit(kind, {
                u: safePath(url),
                st: status,
                msg: safeStr(j.message, 20),
                code: d.error_code !== undefined ? d.error_code : (j.error_code !== undefined ? j.error_code : null),
                desc: safeStr(d.description || j.description || '', 60),
                cap: !!d.captcha,
                pk: !!d.profile_key,
                reg: !!d.region
              });
            } catch (e) {
              emit(kind, { u: safePath(url), st: status, parseErr: true, len: (text || '').length });
            }
          }
          function reportUserinfo(kind, status, text) {
            try {
              var j = JSON.parse(text || '{}');
              emit(kind, {
                st: status,
                hasSub: !!(j && j.sub),
                err: safeStr(j && j.error, 30),
                errDesc: safeStr(j && j.error_description, 60)
              });
            } catch (e) {
              emit(kind, { st: status, parseErr: true, len: (text || '').length });
            }
          }

          emit('BOOT', { u: safePath(location.href), hasFedCM: 'IdentityCredential' in window, plat: safeStr(navigator.platform, 24) });

          // 监听来自 accounts.google.com 的 postMessage（仅记录键名与布尔标记）
          window.addEventListener('message', function(ev) {
            try {
              if (!ev || String(ev.origin || '').indexOf('google.com') === -1) return;
              var raw = ev.data;
              var obj = (typeof raw === 'string') ? JSON.parse(raw) : raw;
              var keys = (obj && typeof obj === 'object') ? Object.keys(obj).slice(0, 10) : [];
              var ar = obj && (obj.authResult || obj.result || obj.params || obj);
              emit('POST_MSG', {
                o: safeStr(ev.origin, 40),
                t: typeof raw,
                k: keys,
                hasTok: !!(ar && typeof ar === 'object' && ar.access_token),
                hasErr: !!(ar && typeof ar === 'object' && ar.error),
                err: safeStr(ar && ar.error, 30),
                evt: safeStr(obj && (obj.type || obj.method || obj.event), 30)
              });
            } catch (e) {
              emit('POST_MSG_RAW', { o: safeStr(ev && ev.origin, 40), t: typeof (ev && ev.data) });
            }
          }, true);

          // 监听 window.open 是否返回有效弹窗句柄
          try {
            var origOpen = window.open;
            window.open = function(url) {
              var w = origOpen.apply(this, arguments);
              emit('WIN_OPEN', { u: safePath(url), ok: !!w });
              return w;
            };
          } catch (e) {}

          // 监听 FedCM navigator.credentials.get
          try {
            if (navigator.credentials && navigator.credentials.get) {
              var origCredGet = navigator.credentials.get.bind(navigator.credentials);
              navigator.credentials.get = function(opts) {
                var isId = !!(opts && opts.identity);
                if (isId) emit('FEDCM_START', { mode: safeStr(opts.identity.mode, 16) });
                return origCredGet(opts).then(function(cred) {
                  if (isId) emit('FEDCM_OK', { hasTok: !!(cred && cred.token) });
                  return cred;
                }, function(err) {
                  if (isId) emit('FEDCM_ERR', { name: safeStr(err && err.name, 24), msg: safeStr(err && err.message, 60) });
                  throw err;
                });
              };
            }
          } catch (e) {}

          // 监听 fetch（仅关注 googleapis userinfo 与 tiktok passport 接口）
          try {
            var origFetch = window.fetch;
            window.fetch = function(input) {
              var url = '';
              try { url = (typeof input === 'string') ? input : ((input && input.url) || String(input)); } catch (e) {}
              var isUserinfo = url.indexOf('googleapis.com/oauth2/v3/userinfo') !== -1;
              var isPassport = url.indexOf('/passport/') !== -1;
              if (!isUserinfo && !isPassport) return origFetch.apply(this, arguments);
              return origFetch.apply(this, arguments).then(function(res) {
                try {
                  res.clone().text().then(function(txt) {
                    if (isUserinfo) reportUserinfo('UI_FETCH', res.status, txt);
                    else reportPassport('PP_FETCH', url, res.status, txt);
                  }).catch(function() {
                    emit(isUserinfo ? 'UI_FETCH' : 'PP_FETCH', { u: safePath(url), st: res.status, bodyErr: true });
                  });
                } catch (e) {}
                return res;
              }, function(err) {
                emit(isUserinfo ? 'UI_NET_ERR' : 'PP_NET_ERR', { u: safePath(url), name: safeStr(err && err.name, 24), msg: safeStr(err && err.message, 60) });
                throw err;
              });
            };
          } catch (e) {}

          // 监听 XMLHttpRequest（passport SDK 可能走 XHR）
          try {
            var origXOpen = XMLHttpRequest.prototype.open;
            var origXSend = XMLHttpRequest.prototype.send;
            XMLHttpRequest.prototype.open = function(method, url) {
              try { this.__omniUrl = String(url || ''); } catch (e) {}
              return origXOpen.apply(this, arguments);
            };
            XMLHttpRequest.prototype.send = function() {
              try {
                var u = this.__omniUrl || '';
                if (u.indexOf('/passport/') !== -1 || u.indexOf('googleapis.com/oauth2/v3/userinfo') !== -1) {
                  var xhr = this;
                  xhr.addEventListener('load', function() {
                    try {
                      var txt = (xhr.responseType === '' || xhr.responseType === 'text') ? xhr.responseText : (xhr.responseType === 'json' ? JSON.stringify(xhr.response) : '');
                      if (u.indexOf('googleapis.com/oauth2/v3/userinfo') !== -1) reportUserinfo('UI_XHR', xhr.status, txt);
                      else reportPassport('PP_XHR', u, xhr.status, txt);
                    } catch (e) {}
                  });
                  xhr.addEventListener('error', function() {
                    emit('XHR_ERR', { u: safePath(u), st: xhr.status });
                  });
                }
              } catch (e) {}
              return origXSend.apply(this, arguments);
            };
          } catch (e) {}

          // 轮询包裹 google.accounts.oauth2.initTokenClient
          var pollCount = 0;
          var timer = setInterval(function() {
            pollCount++;
            try {
              var oa = window.google && window.google.accounts && window.google.accounts.oauth2;
              if (oa && oa.initTokenClient && !oa.__omniHooked) {
                oa.__omniHooked = true;
                emit('GSI_READY', {});
                var origInit = oa.initTokenClient.bind(oa);
                oa.initTokenClient = function(cfg) {
                  cfg = cfg || {};
                  emit('GSI_INIT', { hasCid: !!cfg.client_id, hasScope: !!cfg.scope, hasCb: typeof cfg.callback === 'function', hasErrCb: typeof cfg.error_callback === 'function' });
                  var origCb = cfg.callback;
                  var origErrCb = cfg.error_callback;
                  var wrapped = Object.assign({}, cfg, {
                    callback: function(resp) {
                      var tok = resp && typeof resp.access_token === 'string' ? resp.access_token : '';
                      emit('GSI_CB', { hasTok: tok.length > 0, len: tok.length, err: safeStr(resp && resp.error, 30), errDesc: safeStr(resp && resp.error_description, 60), keys: resp && typeof resp === 'object' ? Object.keys(resp).slice(0, 8) : [] });
                      if (typeof origCb === 'function') return origCb.apply(this, arguments);
                    },
                    error_callback: function(err) {
                      emit('GSI_ERR_CB', { type: safeStr(err && err.type, 30), name: safeStr(err && err.name, 24), msg: safeStr(err && err.message, 60) });
                      if (typeof origErrCb === 'function') return origErrCb.apply(this, arguments);
                    }
                  });
                  var client = origInit(wrapped);
                  if (client && typeof client.requestAccessToken === 'function') {
                    var origReq = client.requestAccessToken.bind(client);
                    client.requestAccessToken = function() {
                      emit('GSI_REQ', {});
                      return origReq.apply(this, arguments);
                    };
                  }
                  return client;
                };
                clearInterval(timer);
              }
            } catch (e) {}
            if (pollCount > 240) clearInterval(timer);
          }, 100);
        })();
    """.trimIndent()
}
