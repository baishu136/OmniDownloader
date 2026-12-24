/**
 * 跨端 JS 插件示例：通用 OpenGraph (og:video / og:image) 媒体探测
 * 可在 Windows / Android / iOS 设置页直接编辑并热重载。
 */
var OmniPlugin = {
  extractVideo: function (ctx, omni) {
    var headers = {};
    if (ctx.config && ctx.config.userAgent) {
      headers['User-Agent'] = ctx.config.userAgent;
    }
    var res = omni.http.get(ctx.url, headers);
    if (!res || res.status >= 400 || !res.body) {
      return null;
    }
    var videoUrl = omni.html.meta(res.body, 'og:video:secure_url')
      || omni.html.meta(res.body, 'og:video:url')
      || omni.html.meta(res.body, 'og:video');
    if (!videoUrl || !/^https?:\/\//i.test(videoUrl)) {
      return null;
    }
    var title = omni.html.meta(res.body, 'og:title') || ctx.url;
    var thumb = omni.html.meta(res.body, 'og:image') || '';
    var ext = /\.m3u8(?:$|\?)/i.test(videoUrl) ? 'm3u8' : (/\.webm(?:$|\?)/i.test(videoUrl) ? 'webm' : 'mp4');
    return {
      title: title,
      author: omni.html.meta(res.body, 'og:site_name') || '',
      thumbnailUrl: thumb,
      platform: ctx.platform || '网络视频',
      url: ctx.url,
      formats: [
        {
          formatId: 'og-default',
          qualityLabel: '默认直链',
          ext: ext,
          url: videoUrl,
          hasAudio: true,
          hasVideo: true
        }
      ]
    };
  },

  extractImages: function (ctx, omni) {
    if (ctx.config && ctx.config.acceptImageFallback === false) {
      return null;
    }
    var res = omni.http.get(ctx.url, {});
    if (!res || res.status >= 400 || !res.body) {
      return null;
    }
    var imgUrl = omni.html.meta(res.body, 'og:image:secure_url') || omni.html.meta(res.body, 'og:image');
    if (!imgUrl || !/^https?:\/\//i.test(imgUrl)) {
      return null;
    }
    return {
      platform: ctx.platform || '网络视频',
      url: ctx.url,
      contentId: omni.crypto.sha256(ctx.url).slice(0, 12),
      title: omni.html.meta(res.body, 'og:title') || '网页图片',
      author: omni.html.meta(res.body, 'og:site_name') || '',
      resources: [
        {
          id: 'og-1',
          url: imgUrl,
          previewUrl: imgUrl,
          watermark: 'original'
        }
      ]
    };
  }
};
