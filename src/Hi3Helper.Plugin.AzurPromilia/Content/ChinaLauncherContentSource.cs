using System.Text.Json;
using Hi3Helper.Plugin.AzurPromilia.GameData;
using Hi3Helper.Plugin.Core.Management;

namespace Hi3Helper.Plugin.AzurPromilia.Content;

internal static class ChinaLauncherContentSource
{
    private const string AssetBase = "https://webstatic.manjuu.com/web/static/azurpromilia.manjuu.com/home/assets/";
    private const string LauncherContentPath = "/pc-launcher/client/launcher/contentconfig";
    private static readonly LauncherSocialItem[] Social =
    [
        new("微博", "https://weibo.com/u/7832445927", AssetBase + "weibo-BLhdyCSZ.png", AssetBase + "weibo-hover-NHMcYBuf.png"),
        new("TapTap", "https://l.taptap.cn/yANLQDH3?channel=rep-rep_xjkzxfe8mjr", AssetBase + "tap-DoxMh1tE.png", AssetBase + "tap-hover-CTGjNvpV.png"),
        new("哔哩哔哩", "https://space.bilibili.com/3546569016085336", AssetBase + "bilibili-DRyh522N.png", AssetBase + "bilibili-hover-CRokrJ4b.png"),
        new("抖音", "https://v.douyin.com/hGo2FaBmk9M/", AssetBase + "douyin-jv4hbaZm.png", AssetBase + "douyin-hover-KBsntWi_.png"),
        new("好游快爆", "https://d.3839.com/ErB", AssetBase + "hykb-CbzeVX5o.png", AssetBase + "hykb-hover-C54mARG7.png")
    ];

    private static readonly ManjuuWebsiteContentSource Source = new(
        "https://api-grp.manjuu.com", "https://azurpromilia.manjuu.com", "zh",
        "/announce/web/resource/listbanner", "imageUrl", Social);

    internal static Task<LauncherContentSnapshot> LoadAsync(HttpClient http, CancellationToken token) =>
        Source.LoadAsync(http, token);

    internal static async Task<LauncherContentSnapshot> LoadAsync(HttpClient http, CancellationToken token,
        Func<(string? Root, string? VersionDirectory)> findVerifiedLauncher)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        Task<LauncherContentSnapshot> website = LoadAsync(http, timeout.Token);
        Task<LauncherContentSnapshot?> launcher = LoadLauncherAsync(http, timeout.Token, findVerifiedLauncher);
        try
        {
            await Task.WhenAll((Task)website, launcher).WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && timeout.IsCancellationRequested) { }

        token.ThrowIfCancellationRequested();
        LauncherContentSnapshot websiteContent = website.IsCompletedSuccessfully ? website.Result
            : new([], [], Social, NewsLoaded: false, CarouselLoaded: false);
        return Combine(websiteContent, launcher.IsCompletedSuccessfully ? launcher.Result : null);
    }

    private static async Task<LauncherContentSnapshot?> LoadLauncherAsync(HttpClient http, CancellationToken token,
        Func<(string? Root, string? VersionDirectory)> findVerifiedLauncher)
    {
        var (root, configuration) = await Task.Run(() =>
        {
            var (directory, versionDirectory) = findVerifiedLauncher();
            var config = ChinaGameReleaseSource.ReadLocalConfiguration(() => versionDirectory,
                ChinaGameReleaseSource.ReadLauncherConfiguration, ChinaGameReleaseSource.IsChinaConfiguration)
                ?? ChinaLauncherBootstrap.ReadCachedConfiguration(token);
            return (directory, config);
        }, token).ConfigureAwait(false);

        if (configuration is not null &&
            await LoadLauncherFeedAsync(http, configuration, token).ConfigureAwait(false) is { CarouselLoaded: true } current)
            return current;

        return ChinaLauncherContentCache.Read(() => root, token);
    }

    internal static async Task<LauncherContentSnapshot?> LoadLauncherFeedAsync(HttpClient http,
        ChinaGameReleaseSource.LauncherConfiguration configuration, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        foreach (Uri origin in ChinaGameReleaseSource.ApiOrigins)
        {
            try
            {
                using JsonDocument json = await ChinaGameReleaseSource.GetAsync(http, origin, LauncherContentPath,
                    configuration, "zh", includeUid: false, timeout.Token).ConfigureAwait(false);
                if (ChinaLauncherContentParser.Parse(json.RootElement) is { CarouselLoaded: true } snapshot)
                    return snapshot;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error) when (error is HttpRequestException or IOException or JsonException) { }
        }
        token.ThrowIfCancellationRequested();
        return null;
    }

    // Keep the website's Events and Notices alongside the desktop launcher's carousel and Info.
    internal static LauncherContentSnapshot Combine(LauncherContentSnapshot website, LauncherContentSnapshot? launcher) =>
        launcher is null ? website : new LauncherContentSnapshot(
            launcher.NewsLoaded
                ? website.News.Where(item => item.Type is LauncherNewsEntryType.Event or LauncherNewsEntryType.Notice)
                    .Concat(launcher.News.Where(item => item.Type == LauncherNewsEntryType.Info))
                    .DistinctBy(item => item.Url).ToArray()
                : website.News,
            launcher.CarouselLoaded ? launcher.Carousel : website.Carousel,
            launcher.Social.Length != 0 ? launcher.Social : website.Social,
            NewsLoaded: website.NewsLoaded, CarouselLoaded: launcher.CarouselLoaded || website.CarouselLoaded);
}
