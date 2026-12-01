using Microsoft.Web.WebView2.Core;

namespace CGWallpaper;

public static class AdBlockHelper
{
    private static readonly string[] BlockedPatterns =
    [
        "doubleclick.net",
        "googlesyndication.com",
        "googleadservices.com",
        "adservice.google.",
        "imasdk.googleapis.com",
        "s0.2mdn.net",
        "youtube.com/pagead/",
        "youtube.com/api/stats/ads",
        "youtube.com/ptracking",
        "youtube.com/get_midroll_info",
        "googlevideo.com/initplayback?source=youtube&oad",
        "&adformat=",
        "&ad_type="
    ];

    public static void Attach(CoreWebView2 core)
    {
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, args) =>
        {
            string url = args.Request.Uri;
            foreach (string pattern in BlockedPatterns)
            {
                if (url.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                {
                    args.Response = core.Environment.CreateWebResourceResponse(null, 403, "Blocked", "");
                    return;
                }
            }
        };
    }
}
