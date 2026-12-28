package com.omni.downloader.ui.components

import android.annotation.SuppressLint
import android.view.MotionEvent
import android.view.View
import android.webkit.WebView
import androidx.webkit.ScriptHandler
import androidx.webkit.UserAgentMetadata
import androidx.webkit.WebSettingsCompat
import androidx.webkit.WebViewCompat
import androidx.webkit.WebViewFeature

/** Change UA, UA Client Hints and the top-level viewport together, before loading. */
internal class WebViewDesktopMode(private val web: WebView, private val nativeMobile: Boolean = false) {
    private val originalAgent = web.settings.userAgentString
    private val originalMetadata = if (WebViewFeature.isFeatureSupported(WebViewFeature.USER_AGENT_METADATA))
        WebSettingsCompat.getUserAgentMetadata(web.settings) else null
    private var script: ScriptHandler? = null
    var desktop = false
        private set

    fun apply(enabled: Boolean) {
        val wasDesktop = desktop
        desktop = enabled
        // 所有登录与浏览模式（含原生移动端 X/Instagram/Facebook）均须保留缩放与拖拽能力
        enableZoomAndTouch(web)
        if (nativeMobile && !enabled) {
            script?.remove()
            script = null
            if (wasDesktop) {
                web.settings.userAgentString = originalAgent
                originalMetadata?.let { WebSettingsCompat.setUserAgentMetadata(web.settings, it) }
            }
            web.settings.useWideViewPort = true
            web.settings.loadWithOverviewMode = false
            web.settings.textZoom = 100
            if (WebViewFeature.isFeatureSupported(WebViewFeature.DOCUMENT_START_SCRIPT)) {
                script = WebViewCompat.addDocumentStartJavaScript(web, MOBILE_ZOOM_SCRIPT, setOf("*"))
            }
            return
        }
        stripRequestedWithHeader(web)
        web.settings.apply {
            userAgentString = if (enabled) BrowserIdentity.desktopUserAgent(originalAgent) else BrowserIdentity.mobileUserAgent(originalAgent)
            useWideViewPort = true
            loadWithOverviewMode = true
            textZoom = 100
        }
        originalMetadata?.let { original ->
            val builder = UserAgentMetadata.Builder(original)
            val brands = original.brandVersionList.filterNot { it.brand.contains("WebView", ignoreCase = true) }
            if (brands.isNotEmpty()) builder.setBrandVersionList(brands)
            val metadata = if (enabled) {
                builder
                    .setMobile(false).setPlatform("Windows").setPlatformVersion("10.0.0")
                    .setArchitecture("x86").setBitness(64).setModel("").setWow64(false).build()
            } else {
                builder.build()
            }
            WebSettingsCompat.setUserAgentMetadata(web.settings, metadata)
        }
        script?.remove(); script = null
        if (WebViewFeature.isFeatureSupported(WebViewFeature.DOCUMENT_START_SCRIPT)) {
            script = WebViewCompat.addDocumentStartJavaScript(
                web,
                if (enabled) VIEWPORT_SCRIPT else MOBILE_ZOOM_SCRIPT,
                setOf("*")
            )
        }
    }

    fun onPageStarted() {
        if (!WebViewFeature.isFeatureSupported(WebViewFeature.DOCUMENT_START_SCRIPT)) {
            web.evaluateJavascript(if (desktop) VIEWPORT_SCRIPT else MOBILE_ZOOM_SCRIPT, null)
        }
    }
    fun onPageFinished() {
        web.evaluateJavascript(if (desktop) VIEWPORT_SCRIPT else MOBILE_ZOOM_SCRIPT, null)
    }
    fun close() { script?.remove(); script = null }

    companion object {
        const val DESKTOP_VIEWPORT_CONTENT = "width=1280, minimum-scale=0.1, maximum-scale=5, user-scalable=yes"

        /**
         * 统一启用 WebView 双指缩放、放大后拖拽滚动，并阻止外层 Compose/Dialog 容器抢占多指手势。
         * OnTouchListener 始终返回 false，不影响网页点击、滚动及验证码滑块拖拽。
         */
        @SuppressLint("ClickableViewAccessibility")
        fun enableZoomAndTouch(web: WebView) {
            web.settings.apply {
                useWideViewPort = true
                setSupportZoom(true)
                builtInZoomControls = true
                displayZoomControls = false
            }
            web.isHorizontalScrollBarEnabled = true
            web.isVerticalScrollBarEnabled = true
            web.isScrollContainer = true
            web.isFocusable = true
            web.isFocusableInTouchMode = true
            web.overScrollMode = View.OVER_SCROLL_IF_CONTENT_SCROLLS
            web.setInitialScale(0)
            web.setOnTouchListener { view, event ->
                when (event.actionMasked) {
                    MotionEvent.ACTION_DOWN,
                    MotionEvent.ACTION_POINTER_DOWN,
                    MotionEvent.ACTION_MOVE -> view.parent?.requestDisallowInterceptTouchEvent(true)
                    MotionEvent.ACTION_UP,
                    MotionEvent.ACTION_CANCEL -> view.parent?.requestDisallowInterceptTouchEvent(false)
                }
                false
            }
        }

        /** 禁用 Chromium 默认发送的 X-Requested-With: <packageName> 头，避免站点 CORS/反爬拦截。 */
        fun stripRequestedWithHeader(web: WebView) {
            if (WebViewFeature.isFeatureSupported(WebViewFeature.REQUESTED_WITH_HEADER_ALLOW_LIST)) {
                WebSettingsCompat.setRequestedWithHeaderOriginAllowList(web.settings, emptySet())
            }
        }

        // 仅调整桌面视口宽度与缩放上下限，并放开根元素 touch-action / overscroll（不影响滑块等子元素自身的 touch-action）。
        internal val VIEWPORT_SCRIPT = """
            (function(){
              if(window.top!==window || window.__omniDesktopViewport) return;
              window.__omniDesktopViewport=true;
              var content='$DESKTOP_VIEWPORT_CONTENT';
              function unlockTouch(){
                var head=document.head||document.documentElement;
                if(head&&!document.getElementById('__omni_zoom_style')){
                  var st=document.createElement('style');
                  st.id='__omni_zoom_style';
                  st.textContent='html,body{touch-action:pan-x pan-y pinch-zoom !important;overscroll-behavior:auto !important;}';
                  head.appendChild(st);
                }
                [document.documentElement,document.body].forEach(function(el){
                  if(!el||!el.style) return;
                  var ta=(el.style.touchAction||'').toLowerCase();
                  if(ta==='none'||ta==='pan-x'||ta==='pan-y') el.style.setProperty('touch-action','pan-x pan-y pinch-zoom','important');
                });
              }
              function apply(){
                unlockTouch();
                if(!document.head) return;
                var tags=document.querySelectorAll('meta[name="viewport" i]');
                if(!tags.length){var tag=document.createElement('meta');tag.name='viewport';tag.content=content;document.head.appendChild(tag);}
                else tags.forEach(function(tag){if(tag.content!==content)tag.content=content;});
              }
              apply();
              new MutationObserver(apply).observe(document,{childList:true,subtree:true,attributes:true,attributeFilter:['content','name','style']});
              document.addEventListener('DOMContentLoaded',apply,{once:true});
            })();
        """.trimIndent()

        // 移动版仅放开 user-scalable=no/0;、过小的 maximum-scale 与根元素 touch-action，保留站点原始 width/initial-scale 布局。
        internal val MOBILE_ZOOM_SCRIPT = """
            (function(){
              if(window.top!==window || window.__omniMobileZoom) return;
              window.__omniMobileZoom=true;
              function unlockTouch(){
                var head=document.head||document.documentElement;
                if(head&&!document.getElementById('__omni_zoom_style')){
                  var st=document.createElement('style');
                  st.id='__omni_zoom_style';
                  st.textContent='html,body{touch-action:pan-x pan-y pinch-zoom !important;overscroll-behavior:auto !important;}';
                  head.appendChild(st);
                }
                [document.documentElement,document.body].forEach(function(el){
                  if(!el||!el.style) return;
                  var ta=(el.style.touchAction||'').toLowerCase();
                  if(ta==='none'||ta==='pan-x'||ta==='pan-y') el.style.setProperty('touch-action','pan-x pan-y pinch-zoom','important');
                });
              }
              function unlock(raw){
                var parts=String(raw||'').split(/[,;]+/).map(function(s){return s.trim();}).filter(Boolean);
                var out=[],hasScalable=false,hasMax=false,changed=false;
                for(var i=0;i<parts.length;i++){
                  var p=parts[i],kv=p.split('=');
                  if(kv.length===2){
                    var k=kv[0].trim().toLowerCase().replace(/[;\s]+$/g,''),v=kv[1].trim().toLowerCase().replace(/[;\s]+$/g,'');
                    if(k==='user-scalable'){
                      hasScalable=true;
                      if(v==='no'||v==='0'||v==='false'||v==='none'){out.push('user-scalable=yes');changed=true;continue;}
                    }else if(k==='maximum-scale'){
                      hasMax=true;
                      var n=parseFloat(v);
                      if(!isNaN(n)&&n<5){out.push('maximum-scale=5');changed=true;continue;}
                    }else if(k==='minimum-scale'){
                      var mn=parseFloat(v);
                      if(!isNaN(mn)&&mn>1){out.push('minimum-scale=1');changed=true;continue;}
                    }
                    out.push(k+'='+v);
                    continue;
                  }
                  out.push(p);
                }
                if(!hasScalable){out.push('user-scalable=yes');changed=true;}
                if(!hasMax){out.push('maximum-scale=5');changed=true;}
                return changed?out.join(', '):null;
              }
              function apply(){
                unlockTouch();
                if(!document.head) return;
                document.querySelectorAll('meta[name="viewport" i]').forEach(function(tag){
                  var next=unlock(tag.content);
                  if(next!==null&&next!==tag.content) tag.content=next;
                });
              }
              apply();
              new MutationObserver(apply).observe(document,{childList:true,subtree:true,attributes:true,attributeFilter:['content','name','style']});
              document.addEventListener('DOMContentLoaded',apply,{once:true});
            })();
        """.trimIndent()
    }
}
