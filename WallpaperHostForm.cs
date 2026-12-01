using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace CGWallpaper;

public class WallpaperHostForm : Form
{
    private MonitorInfoItem _monitor;
    private Image? _image;
    private WallpaperFitMode _fitMode = WallpaperFitMode.Fill;
    private double _offsetX = 0.5;
    private double _offsetY = 0.5;
    private WebView2? _webView;
    private readonly Panel _loadingOverlay;
    private bool _webReady;
    private string? _pendingUrl;
    private string? _currentTarget;
    private string? _webInjectJs;
    private bool _isLoadingWeb;
    private readonly System.Windows.Forms.Timer _loadingTimer;
    private DateTime _loadingStart;
    private float _spinnerAngle;

    private sealed class DoubleBufferedPanel : Panel
    {
        public DoubleBufferedPanel() => DoubleBuffered = true;
    }

    public WallpaperHostForm(MonitorInfoItem monitor)
    {
        _monitor = monitor;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.Black;
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);

        _loadingOverlay = new DoubleBufferedPanel
        {
            Dock = DockStyle.Fill,
            Visible = false,
            BackColor = Color.FromArgb(11, 11, 12)
        };
        _loadingOverlay.Paint += LoadingOverlay_Paint;
        Controls.Add(_loadingOverlay);

        _loadingTimer = new System.Windows.Forms.Timer { Interval = 33 };
        _loadingTimer.Tick += (_, _) =>
        {
            if (!_isLoadingWeb) { _loadingTimer.Stop(); return; }
            _spinnerAngle = (_spinnerAngle + 10f) % 360f;
            _loadingOverlay.Invalidate();
        };
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
            cp.ExStyle |= 0x00080000; // WS_EX_LAYERED
            cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;

    public void Attach()
    {
        if (!IsHandleCreated) CreateHandle();
        DesktopLayer.AttachToDesktop(Handle, _monitor.Left, _monitor.Top, _monitor.Width, _monitor.Height);
        DesktopLayer.EnsureZOrder(Handle);
    }

    public void UpdateMonitor(MonitorInfoItem monitor)
    {
        _monitor = monitor;
        Attach();
    }

    public void ShowImage(string path, WallpaperFitMode fitMode, double offsetX = 0.5, double offsetY = 0.5, double softness = 0.0)
    {
        if (!File.Exists(path)) return;
        HideWebView();

        byte[] bytes = File.ReadAllBytes(path);
        using var ms = new MemoryStream(bytes);
        using var tmp = Image.FromStream(ms);
        var bmp = new Bitmap(tmp);

        if (softness > 0.05)
        {
            ApplyFastSoften(bmp, softness);
        }

        var old = _image;
        _image = bmp;
        _fitMode = fitMode;
        _offsetX = Math.Clamp(offsetX, 0.0, 1.0);
        _offsetY = Math.Clamp(offsetY, 0.0, 1.0);
        old?.Dispose();
        Invalidate();
    }

    private static unsafe void ApplyFastSoften(Bitmap bmp, double softness)
    {
        int passes = softness >= 1.8 ? 2 : 1;
        int w = bmp.Width;
        int h = bmp.Height;
        if (w < 3 || h < 3) return;

        var rect = new Rectangle(0, 0, w, h);
        var data = bmp.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadWrite, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride;
            int total = stride * h;
            byte[] src = new byte[total];
            byte[] dst = new byte[total];
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, src, 0, total);

            double blend = Math.Clamp(softness / 3.0, 0.15, 1.0);
            for (int p = 0; p < passes; p++)
            {
                Buffer.BlockCopy(src, 0, dst, 0, total);
                for (int y = 1; y < h - 1; y++)
                {
                    int row = y * stride;
                    for (int x = 1; x < w - 1; x++)
                    {
                        int idx = row + x * 4;
                        for (int c = 0; c < 3; c++)
                        {
                            int avg = (src[idx - stride - 4 + c] + src[idx - stride + c] + src[idx - stride + 4 + c] +
                                       src[idx - 4 + c]          + src[idx + c]          + src[idx + 4 + c] +
                                       src[idx + stride - 4 + c] + src[idx + stride + c] + src[idx + stride + 4 + c]) / 9;
                            dst[idx + c] = (byte)(src[idx + c] * (1.0 - blend) + avg * blend);
                        }
                    }
                }
                Buffer.BlockCopy(dst, 0, src, 0, total);
            }
            System.Runtime.InteropServices.Marshal.Copy(src, 0, data.Scan0, total);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    private static string BuildCssFilter(double softness)
    {
        if (softness <= 0.05) return "none";
        string blur = softness.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
        string contrast = (1.0 - softness * 0.025).ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
        return $"blur({blur}px) contrast({contrast})";
    }

    public void ShowVideo(string path, WallpaperFitMode fitMode, bool muteAudio, double offsetX = 0.5, double offsetY = 0.5, double softness = 0.0)
    {
        if (!File.Exists(path)) return;
        _webInjectJs = null;
        string objectFit = MapObjectFit(fitMode);
        string ox = (Math.Clamp(offsetX, 0.0, 1.0) * 100.0).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        string oy = (Math.Clamp(offsetY, 0.0, 1.0) * 100.0).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        string cssFilter = BuildCssFilter(softness);
        string fileUrl = new Uri(path).AbsoluteUri;
        string mutedAttr = muteAudio ? "muted" : "";
        string html = $@"<!DOCTYPE html>
<html><body style='margin:0;padding:0;overflow:hidden;background:#000;'>
<video autoplay loop {mutedAttr} playsinline style='width:100vw;height:100vh;object-fit:{objectFit};object-position:{ox}% {oy}%;filter:{cssFilter};display:block;'>
  <source src='{fileUrl}'/>
</video></body></html>";
        ShowWebContent(html, isHtml: true, muteAudio: muteAudio);
    }

    public void ShowWebPage(string url, bool muteAudio, WallpaperFitMode fitMode = WallpaperFitMode.Fill, double offsetX = 0.5, double offsetY = 0.5, double softness = 0.0)
    {
        string pathOnly = url.Split('?')[0].ToLowerInvariant();
        if (pathOnly.EndsWith(".m3u8"))
        {
            ShowHlsStream(url, fitMode, muteAudio, offsetX, offsetY, softness);
            return;
        }
        if (pathOnly.EndsWith(".mp4") || pathOnly.EndsWith(".webm"))
        {
            ShowVideoUrl(url, fitMode, muteAudio, offsetX, offsetY, softness);
            return;
        }
        _webInjectJs = BuildVideoPageCssJs(fitMode, offsetX, offsetY, softness);
        ShowWebContent(url, isHtml: false, muteAudio: muteAudio);
    }

    private static string BuildVideoPageCssJs(WallpaperFitMode fitMode, double offsetX, double offsetY, double softness)
    {
        string objectFit = MapObjectFit(fitMode);
        string ox = (Math.Clamp(offsetX, 0.0, 1.0) * 100.0).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        string oy = (Math.Clamp(offsetY, 0.0, 1.0) * 100.0).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        string cssFilter = BuildCssFilter(softness);
        return $"window.__ewCfg={{fit:'{objectFit}',pos:'{ox}% {oy}%',filter:'{cssFilter}'}}; if(window.__ewApply) window.__ewApply();";
    }

    private const string DocumentStartVideoScript = @"(() => {
  if (!location.protocol.startsWith('http')) return;
  let readySent = false;
  let cleanTicks = 0;
  let lastClickTs = 0;
  const clickSkip = () => {
    const candidates = Array.from(document.querySelectorAll(
      'button.ytp-skip-ad-button, button.ytp-ad-skip-button, button.ytp-ad-skip-button-modern, .ytp-ad-skip-button-slot button, .ytp-ad-action-interstitial button, button, [role=""button""]'
    ));
    for (const el of candidates) {
      const txt = (el.innerText || el.textContent || el.getAttribute('aria-label') || '').replace(/\s+/g, ' ').trim();
      const isSkipClass = el.className && typeof el.className === 'string' && /ytp-skip-ad-button|ytp-ad-skip-button|ytp-ad-overlay-close/i.test(el.className);
      const isSkipText = /^(skip(\s*ad[s]?)?|ignorer(\s*l'annonce)?)$/i.test(txt);
      if (isSkipClass || isSkipText) {
        const rect = el.getBoundingClientRect();
        if (rect.width > 10 && rect.width < 320 && rect.height > 10 && rect.height < 120) {
          const st = getComputedStyle(el);
          if (st.display === 'none' || st.visibility === 'hidden' || st.opacity === '0') continue;
          const now = Date.now();
          if (now - lastClickTs > 450) {
            lastClickTs = now;
            const cx = Math.round(rect.left + rect.width / 2);
            const cy = Math.round(rect.top + rect.height / 2);
            window.chrome?.webview?.postMessage('ew_click:' + cx + ',' + cy);
          }
          try { el.click(); } catch {}
          return true;
        }
      }
    }
    return false;
  };
  const injectCss = () => {
    const target = document.head || document.documentElement;
    if (!target || document.getElementById('__ew_boot_css')) return;
    const hideCss = document.createElement('style');
    hideCss.id = '__ew_boot_css';
    hideCss.textContent = `
      html, body, ytd-app { background: #000 !important; overflow: hidden !important; }
      ytd-masthead, #masthead-container, #secondary, #below, #chat, #chat-container,
      ytd-live-chat-frame, ytd-consent-bump-v2-lightbox, tp-yt-iron-overlay-backdrop,
      .ytp-chrome-top, .ytp-chrome-bottom, .ytp-gradient-top, .ytp-gradient-bottom,
      .ytp-ce-element, .ytp-pause-overlay, .ytp-watermark,
      .ytp-ad-overlay-container, .ytp-ad-player-overlay-instream-info { display: none !important; opacity: 0 !important; pointer-events: none !important; }
    `;
    target.appendChild(hideCss);
  };

  window.__ewApply = () => {
    injectCss();
    const cfg = window.__ewCfg || { fit: 'cover', pos: '50.0% 50.0%', filter: 'none' };
    const consentBtn = Array.from(document.querySelectorAll('button')).find(b => /reject all|tout refuser/i.test(b.innerText || b.getAttribute('aria-label') || ''));
    if (consentBtn) consentBtn.click();

    const v = document.querySelector('video');
    if (!v || (!v.src && v.readyState === 0)) return false;

    const hasSkipBtn = clickSkip();

    const isVisible = (sel) => {
      const el = document.querySelector(sel);
      if (!el) return false;
      const st = getComputedStyle(el);
      if (st.display === 'none' || st.visibility === 'hidden' || st.opacity === '0') return false;
      const r = el.getBoundingClientRect();
      return r.width > 0 && r.height > 0;
    };
    const hasInterstitial = isVisible('.ytp-ad-action-interstitial') || isVisible('.ytp-ad-player-overlay-instream-info');
    const isAd = !!document.querySelector('.ad-showing, .ad-interrupting') || hasInterstitial || hasSkipBtn;
    if (isAd) {
      cleanTicks = 0;
      v.muted = true;
      v.loop = false;
      try { v.playbackRate = 16; } catch {}
      if (readySent) {
        readySent = false;
        window.chrome?.webview?.postMessage('ew_hide');
      }
    } else {
      if (v.playbackRate !== 1) { try { v.playbackRate = 1; } catch {} }
      if (!location.hostname.includes('youtube.com')) v.loop = true;
      if (v.readyState >= 2) cleanTicks++;
    }

    v.muted = true;
    if (v.paused) v.play().catch(() => {});

    v.style.setProperty('position', 'fixed', 'important');
    v.style.setProperty('top', '0', 'important');
    v.style.setProperty('left', '0', 'important');
    v.style.setProperty('width', '100vw', 'important');
    v.style.setProperty('height', '100vh', 'important');
    v.style.setProperty('max-width', 'none', 'important');
    v.style.setProperty('max-height', 'none', 'important');
    v.style.setProperty('object-fit', cfg.fit, 'important');
    v.style.setProperty('object-position', cfg.pos, 'important');
    v.style.setProperty('filter', cfg.filter, 'important');
    v.style.setProperty('z-index', '2147483647', 'important');
    v.style.setProperty('background', '#000', 'important');

    let p = v.parentElement;
    while (p && p !== document.documentElement) {
      p.style.setProperty('transform', 'none', 'important');
      p.style.setProperty('filter', 'none', 'important');
      p.style.setProperty('perspective', 'none', 'important');
      p.style.setProperty('contain', 'none', 'important');
      p.style.setProperty('isolation', 'auto', 'important');
      p.style.setProperty('z-index', 'auto', 'important');
      p.style.setProperty('overflow', 'visible', 'important');
      p = p.parentElement;
    }

    if (!isAd && cleanTicks >= 4 && !readySent) {
      readySent = true;
      window.chrome?.webview?.postMessage('ew_ready');
    }
    return !isAd && cleanTicks >= 4;
  };

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', () => window.__ewApply());
  } else {
    window.__ewApply();
  }
  const timer = setInterval(() => { window.__ewApply(); }, 150);
  setTimeout(() => {
    if (!location.hostname.includes('youtube.com')) clearInterval(timer);
    if (!readySent) {
      readySent = true;
      window.chrome?.webview?.postMessage('ew_ready');
    }
  }, 30000);
})();";

    private void ShowVideoUrl(string url, WallpaperFitMode fitMode, bool muteAudio, double offsetX, double offsetY, double softness)
    {
        _webInjectJs = null;
        string objectFit = MapObjectFit(fitMode);
        string ox = (Math.Clamp(offsetX, 0.0, 1.0) * 100.0).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        string oy = (Math.Clamp(offsetY, 0.0, 1.0) * 100.0).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        string cssFilter = BuildCssFilter(softness);
        string mutedAttr = muteAudio ? "muted" : "";
        string safeUrl = System.Net.WebUtility.HtmlEncode(url);
        string html = $@"<!DOCTYPE html>
<html><body style='margin:0;padding:0;overflow:hidden;background:#000;'>
<video autoplay loop {mutedAttr} playsinline style='width:100vw;height:100vh;object-fit:{objectFit};object-position:{ox}% {oy}%;filter:{cssFilter};display:block;'>
  <source src='{safeUrl}'/>
</video></body></html>";
        ShowWebContent(html, isHtml: true, muteAudio: muteAudio);
    }

    private void ShowHlsStream(string m3u8Url, WallpaperFitMode fitMode, bool muteAudio, double offsetX, double offsetY, double softness)
    {
        _webInjectJs = null;
        string objectFit = MapObjectFit(fitMode);
        string ox = (Math.Clamp(offsetX, 0.0, 1.0) * 100.0).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        string oy = (Math.Clamp(offsetY, 0.0, 1.0) * 100.0).ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
        string cssFilter = BuildCssFilter(softness);
        string mutedAttr = muteAudio ? "muted" : "";
        string jsUrl = System.Text.Json.JsonSerializer.Serialize(m3u8Url);
        string html = $@"<!DOCTYPE html>
<html><body style='margin:0;padding:0;overflow:hidden;background:#000;'>
<video id='v' autoplay {mutedAttr} playsinline style='width:100vw;height:100vh;object-fit:{objectFit};object-position:{ox}% {oy}%;filter:{cssFilter};display:block;'></video>
<script src='https://cdn.jsdelivr.net/npm/hls.js@1'></script>
<script>
  const v = document.getElementById('v');
  const src = {jsUrl};
  if (typeof Hls !== 'undefined' && Hls.isSupported()) {{
    const hls = new Hls({{ lowLatencyMode: true, backBufferLength: 30 }});
    hls.loadSource(src);
    hls.attachMedia(v);
    hls.on(Hls.Events.MANIFEST_PARSED, () => v.play().catch(() => {{}}));
    hls.on(Hls.Events.ERROR, (e, data) => {{
      if (data.fatal) {{
        if (data.type === Hls.ErrorTypes.NETWORK_ERROR) setTimeout(() => hls.startLoad(), 2000);
        else if (data.type === Hls.ErrorTypes.MEDIA_ERROR) hls.recoverMediaError();
      }}
    }});
  }} else if (v.canPlayType('application/vnd.apple.mpegurl')) {{
    v.src = src;
    v.play().catch(() => {{}});
  }}
</script></body></html>";
        ShowWebContent(html, isHtml: true, muteAudio: muteAudio);
    }

    private static string MapObjectFit(WallpaperFitMode fitMode) => fitMode switch
    {
        WallpaperFitMode.Fit => "contain",
        WallpaperFitMode.Stretch => "fill",
        WallpaperFitMode.Center => "none",
        _ => "cover"
    };

    private async void ShowWebContent(string target, bool isHtml, bool muteAudio)
    {
        var old = _image;
        _image = null;
        old?.Dispose();
        Invalidate();

        if (_webView == null)
        {
            _webView = new WebView2
            {
                Dock = DockStyle.Fill,
                DefaultBackgroundColor = Color.Black
            };
            Controls.Add(_webView);
        }
        string targetKey = (isHtml ? "HTML:" : "URL:") + target;
        if (_webReady && _webView.CoreWebView2 != null && !isHtml && _currentTarget == targetKey)
        {
            _webView.CoreWebView2.IsMuted = muteAudio;
            if (!string.IsNullOrEmpty(_webInjectJs))
            {
                try { await _webView.CoreWebView2.ExecuteScriptAsync(_webInjectJs); } catch { }
            }
            return;
        }
        _currentTarget = targetKey;
        _isLoadingWeb = !isHtml;
        _webView.Visible = true;
        if (_isLoadingWeb)
        {
            _loadingStart = DateTime.UtcNow;
            _loadingOverlay.Visible = true;
            _loadingOverlay.BringToFront();
            _loadingTimer.Start();
            _loadingOverlay.Invalidate();
        }
        else
        {
            _loadingOverlay.Visible = false;
            _loadingTimer.Stop();
            _webView.BringToFront();
        }

        if (!_webReady)
        {
            _pendingUrl = isHtml ? "HTML:" + target : target;
            try
            {
                string userData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EasyWallpaper", "WebView2");
                var env = await CoreWebView2Environment.CreateAsync(null, userData);
                await _webView.EnsureCoreWebView2Async(env);
                _webView.CoreWebView2.IsMuted = muteAudio;
                _webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                _webView.CoreWebView2.Settings.AreDevToolsEnabled = false;
                _webView.CoreWebView2.WebMessageReceived += (_, e) =>
                {
                    string msg = e.TryGetWebMessageAsString();
                    if (msg == "ew_ready" && _webView != null)
                    {
                        BeginInvoke(() =>
                        {
                            _isLoadingWeb = false;
                            _loadingTimer.Stop();
                            _loadingOverlay.Visible = false;
                            if (_webView != null)
                            {
                                _webView.Visible = true;
                                _webView.BringToFront();
                            }
                        });
                    }
                    else if (msg == "ew_hide" && _webView != null)
                    {
                        BeginInvoke(() =>
                        {
                            _isLoadingWeb = true;
                            _loadingOverlay.Visible = true;
                            _loadingOverlay.BringToFront();
                            _loadingTimer.Start();
                            _loadingOverlay.Invalidate();
                        });
                    }
                    else if (msg.StartsWith("ew_click:", StringComparison.Ordinal) && _webView?.CoreWebView2 != null)
                    {
                        var parts = msg.Substring(9).Split(',');
                        if (parts.Length == 2 && int.TryParse(parts[0], out int cx) && int.TryParse(parts[1], out int cy))
                        {
                            BeginInvoke(async () => await DispatchTrustedClickAsync(cx, cy));
                        }
                    }
                };
                await _webView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(DocumentStartVideoScript);
                _webView.CoreWebView2.DOMContentLoaded += async (_, _) =>
                {
                    if (!string.IsNullOrEmpty(_webInjectJs) && _webView?.CoreWebView2 != null)
                    {
                        try { await _webView.CoreWebView2.ExecuteScriptAsync(_webInjectJs); } catch { }
                    }
                };
                _webView.CoreWebView2.NavigationCompleted += async (_, _) =>
                {
                    if (!string.IsNullOrEmpty(_webInjectJs) && _webView?.CoreWebView2 != null)
                    {
                        try { await _webView.CoreWebView2.ExecuteScriptAsync(_webInjectJs); } catch { }
                    }
                };
                _webReady = true;
                if (_pendingUrl.StartsWith("HTML:"))
                    _webView.CoreWebView2.NavigateToString(_pendingUrl.Substring(5));
                else
                    _webView.CoreWebView2.Navigate(_pendingUrl);
            }
            catch { }
        }
        else if (_webView.CoreWebView2 != null)
        {
            _webView.CoreWebView2.IsMuted = muteAudio;
            if (isHtml)
                _webView.CoreWebView2.NavigateToString(target);
            else
                _webView.CoreWebView2.Navigate(target);
        }
    }

    private async Task DispatchTrustedClickAsync(int x, int y)
    {
        if (_webView?.CoreWebView2 == null) return;
        try
        {
            string p0 = $"{{\"type\":\"mouseMoved\",\"x\":{x},\"y\":{y}}}";
            string p1 = $"{{\"type\":\"mousePressed\",\"x\":{x},\"y\":{y},\"button\":\"left\",\"buttons\":1,\"clickCount\":1}}";
            string p2 = $"{{\"type\":\"mouseReleased\",\"x\":{x},\"y\":{y},\"button\":\"left\",\"buttons\":0,\"clickCount\":1}}";
            await _webView.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", p0);
            await _webView.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", p1);
            await _webView.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", p2);
        }
        catch { }
    }

    private void HideWebView()
    {
        _currentTarget = null;
        _isLoadingWeb = false;
        _loadingOverlay.Visible = false;
        _loadingTimer.Stop();
        if (_webView != null)
        {
            _webView.Visible = false;
            if (_webReady && _webView.CoreWebView2 != null)
                _webView.CoreWebView2.Navigate("about:blank");
        }
    }

    private void LoadingOverlay_Paint(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.FromArgb(11, 11, 12));

        using (var gridPen = new Pen(Color.FromArgb(20, 20, 24), 1))
        {
            for (int gx = 0; gx < ClientSize.Width; gx += 64)
                g.DrawLine(gridPen, gx, 0, gx, ClientSize.Height);
            for (int gy = 0; gy < ClientSize.Height; gy += 64)
                g.DrawLine(gridPen, 0, gy, ClientSize.Width, gy);
        }

        int boxW = Math.Min(540, ClientSize.Width - 60);
        int boxH = 160;
        int bx = (ClientSize.Width - boxW) / 2;
        int by = (ClientSize.Height - boxH) / 2;

        using var cardBrush = new SolidBrush(Color.FromArgb(18, 18, 21));
        using var borderPen = new Pen(Color.FromArgb(46, 46, 50), 1);
        g.FillRectangle(cardBrush, bx, by, boxW, boxH);
        g.DrawRectangle(borderPen, bx, by, boxW, boxH);

        int spSize = 36;
        int sx = (ClientSize.Width - spSize) / 2;
        int sy = by + 26;
        using var trackPen = new Pen(Color.FromArgb(46, 46, 50), 3);
        using var arcPen = new Pen(Color.FromArgb(250, 250, 250), 3) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawEllipse(trackPen, sx, sy, spSize, spSize);
        g.DrawArc(arcPen, sx, sy, spSize, spSize, _spinnerAngle, 100f);

        double elapsed = Math.Max(0, (DateTime.UtcNow - _loadingStart).TotalSeconds);
        using var titleFont = new Font("Segoe UI", 13.5f, FontStyle.Bold);
        using var subFont = new Font("Segoe UI", 9.5f, FontStyle.Regular);
        using var titleBrush = new SolidBrush(Color.FromArgb(250, 250, 250));
        using var subBrush = new SolidBrush(Color.FromArgb(142, 142, 147));
        using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

        g.DrawString("Préparation du flux en direct", titleFont, titleBrush, new RectangleF(bx + 16, by + 76, boxW - 32, 32), sf);
        g.DrawString($"Mise en plein écran et passage des publicités  ·  {elapsed:F1} s", subFont, subBrush, new RectangleF(bx + 16, by + 110, boxW - 32, 24), sf);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        if (_image == null) return;

        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.SmoothingMode = SmoothingMode.HighQuality;
        int cw = ClientSize.Width;
        int ch = ClientSize.Height;
        int iw = _image.Width;
        int ih = _image.Height;
        if (cw <= 0 || ch <= 0 || iw <= 0 || ih <= 0) return;

        if (_fitMode == WallpaperFitMode.Stretch)
        {
            g.DrawImage(_image, 0, 0, cw, ch);
        }
        else if (_fitMode == WallpaperFitMode.Center)
        {
            int dx = iw > cw ? -(int)((iw - cw) * _offsetX) : (cw - iw) / 2;
            int dy = ih > ch ? -(int)((ih - ch) * _offsetY) : (ch - ih) / 2;
            g.DrawImage(_image, dx, dy, iw, ih);
        }
        else if (_fitMode == WallpaperFitMode.Fit)
        {
            double scale = Math.Min((double)cw / iw, (double)ch / ih);
            int dw = (int)(iw * scale);
            int dh = (int)(ih * scale);
            g.DrawImage(_image, (cw - dw) / 2, (ch - dh) / 2, dw, dh);
        }
        else
        {
            double scale = Math.Max((double)cw / iw, (double)ch / ih);
            int dw = (int)(iw * scale);
            int dh = (int)(ih * scale);
            int dx = dw > cw ? -(int)((dw - cw) * _offsetX) : (cw - dw) / 2;
            int dy = dh > ch ? -(int)((dh - ch) * _offsetY) : (ch - dh) / 2;
            g.DrawImage(_image, dx, dy, dw, dh);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _loadingTimer.Stop();
            _loadingTimer.Dispose();
            _image?.Dispose();
            _image = null;
            _webView?.Dispose();
            _webView = null;
        }
        base.Dispose(disposing);
    }
}
