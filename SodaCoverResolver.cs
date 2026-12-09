using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace SodaCover;

/// <summary>封面从哪来的：本机汽水缓存，或者免登录搜索接口。</summary>
public enum SodaCoverSource
{
    LocalCache,
    Search
}

/// <summary>解析结果。标题和歌手来自命中的那条缓存/搜索结果。</summary>
public sealed record SodaCoverResult(
    string Url,
    SodaCoverSource Source,
    string? Title = null,
    string? Artist = null);

public sealed class SodaCoverOptions
{
    /// <summary>汽水本机缓存路径，默认取当前用户的 Roaming\SodaMusic\LunaCacheV2\entries.db。</summary>
    public string? CachePath { get; init; } = SodaCoverResolver.DefaultCachePath;

    /// <summary>免登录搜索接口，按顺序尝试。</summary>
    public IReadOnlyList<string> SearchEndpoints { get; init; } = SodaCoverResolver.DefaultSearchEndpoints;

    /// <summary>单次搜索请求超时。</summary>
    public TimeSpan SearchTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>可选日志回调，出错和本地命中时调用。</summary>
    public Action<string>? Log { get; init; }
}

/// <summary>
/// 汽水音乐封面解析器：先读本机 LunaCacheV2 缓存，没命中再走免登录搜索。
/// 不依赖次元电台，只要歌名和歌手就能用。
/// </summary>
public sealed class SodaCoverResolver : IDisposable
{
    public static string DefaultCachePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "SodaMusic",
        "LunaCacheV2",
        "entries.db");

    public static IReadOnlyList<string> DefaultSearchEndpoints { get; } = new[]
    {
        "https://itapi.top/api/qsyy",
        "https://api.sk89.cn/api/qsyy.php"
    };

    private const string ImageBase = "https://p3-luna.douyinpic.com/img/";
    private static readonly byte[] LocalMarker = Encoding.UTF8.GetBytes("disabled\u00b3");
    private static readonly byte[] TrackMarker = [0xA5, (byte)'t', (byte)'r', (byte)'a', (byte)'c', (byte)'k'];
    private static readonly byte[] CoverPrefix = Encoding.UTF8.GetBytes("tos-cn-");
    private static readonly char[] TitleSuffixStart = ['(', '（'];
    private static readonly char[] AliasStart = ['(', '（'];
    private static readonly string[] ArtistSeparators =
    [
        ",", "，", "/", "、", "&", "|", " feat. ", "feat."
    ];

    private readonly SodaCoverOptions _options;
    private readonly HttpClient _http;
    private readonly object _cacheGate = new();
    private SodaLocalTrack[]? _localTracks;
    private long _localLength;
    private DateTime _localWrite;

    public SodaCoverResolver(SodaCoverOptions? options = null)
    {
        _options = options ?? new SodaCoverOptions();
        _http = new HttpClient
        {
            Timeout = _options.SearchTimeout > TimeSpan.Zero
                ? _options.SearchTimeout
                : TimeSpan.FromSeconds(15)
        };
    }

    /// <summary>只查本机缓存，不发网络请求。适合先同步试一下。</summary>
    public SodaCoverResult? ResolveLocal(string title, string artist)
    {
        var titleText = title?.Trim() ?? string.Empty;
        if (titleText.Length == 0) return null;

        var artistNames = SplitArtists(artist)
            .Select(name => name.Trim())
            .Where(name => name.Length > 0)
            .ToArray();

        SodaLocalTrack? best = null;
        foreach (var track in GetLocalTracks())
        {
            if (!TitleMatches(titleText, track.Title)) continue;

            // 同一首歌在缓存里可能有多个版本，歌手得能在记录原文里找到。
            if (artistNames.Length > 0 &&
                !artistNames.Any(name => track.Raw.Contains(name, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (best is null || track.RequestTime > best.RequestTime) best = track;
        }

        if (best is null) return null;

        var url = LocalCoverUrl(best.BaseUrl, best.CoverUri);
        return url is null
            ? null
            : new SodaCoverResult(url, SodaCoverSource.LocalCache, best.Title);
    }

    /// <summary>先查本地，没命中再走免登录搜索。</summary>
    public async Task<SodaCoverResult?> ResolveAsync(
        string title,
        string artist,
        CancellationToken cancellationToken = default)
    {
        var local = await Task.Run(() => ResolveLocal(title, artist), cancellationToken).ConfigureAwait(false);
        if (local is not null)
        {
            _options.Log?.Invoke($"汽水本地封面命中：{local.Title}");
            return local;
        }

        return await SearchAsync(title, artist, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>直接走免登录搜索，跳过本地缓存。</summary>
    public async Task<SodaCoverResult?> SearchAsync(
        string title,
        string artist,
        CancellationToken cancellationToken = default)
    {
        var titleText = title?.Trim() ?? string.Empty;
        if (titleText.Length == 0) return null;

        var artistKey = ArtistKey(artist);
        var endpoints = _options.SearchEndpoints ?? DefaultSearchEndpoints;

        foreach (var endpoint in endpoints)
        {
            try
            {
                var result = await SearchEndpointAsync(endpoint, titleText, artistKey, cancellationToken)
                    .ConfigureAwait(false);
                if (result is not null) return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                _options.Log?.Invoke($"汽水封面接口失败（{endpoint}）：{exception.Message}");
            }
        }

        return null;
    }

    public void Dispose() => _http.Dispose();

    private async Task<SodaCoverResult?> SearchEndpointAsync(
        string endpoint,
        string title,
        string artistKey,
        CancellationToken cancellationToken)
    {
        // n 是搜索结果序号，不是页大小；同名翻唱和版本曲不少，逐个比对。
        for (var index = 1; index <= 8; index++)
        {
            var request = $"{endpoint}?msg={Uri.EscapeDataString(title)}&n={index}&type=json";
            using var response = await _http.GetAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) continue;

            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) continue;

            var candidateTitle = StringProperty(root, "title");
            if (!TitleMatches(title, candidateTitle)) continue;

            var singer = StringProperty(root, "singer");
            if (artistKey.Length > 0 && !ArtistMatches(singer, artistKey)) continue;

            var cover = SearchCoverUrl(StringProperty(root, "cover"));
            if (cover is not null)
            {
                return new SodaCoverResult(cover, SodaCoverSource.Search, candidateTitle, singer);
            }
        }

        return null;
    }

    private SodaLocalTrack[] GetLocalTracks()
    {
        var path = _options.CachePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return [];

        try
        {
            var info = new FileInfo(path);
            lock (_cacheGate)
            {
                if (_localTracks is not null &&
                    _localLength == info.Length &&
                    _localWrite == info.LastWriteTimeUtc)
                {
                    return _localTracks;
                }

                var bytes = ReadLocalFile(path);
                var tracks = ParseLocalTracks(bytes);
                _localTracks = tracks;
                _localLength = bytes.Length;
                _localWrite = info.LastWriteTimeUtc;
                return tracks;
            }
        }
        catch (Exception exception)
        {
            _options.Log?.Invoke($"汽水本地封面缓存读取失败：{exception.Message}");
            return [];
        }
    }

    private static byte[] ReadLocalFile(string path)
    {
        // 汽水自己开着这个文件，普通 File.ReadAllBytes 会报被另一个进程占用。
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static SodaLocalTrack[] ParseLocalTracks(byte[] bytes)
    {
        var tracks = new List<SodaLocalTrack>();
        var search = 0;

        while (true)
        {
            var markerAt = bytes.AsSpan(search).IndexOf(LocalMarker);
            if (markerAt < 0) break;
            markerAt += search;

            var idAt = markerAt + LocalMarker.Length;
            if (!IsAsciiDigits(bytes, idAt, 19))
            {
                search = markerAt + 1;
                continue;
            }

            var titleAt = idAt + 19;
            if (titleAt >= bytes.Length)
            {
                search = titleAt;
                continue;
            }

            // 标题前的字段头会随标题长度变长，0xAB/0xAF 是一位，0xD9 0x23 这种是两位。
            var prefix = bytes[titleAt];
            titleAt += prefix is >= 0xC0 and <= 0xDF ? 2
                : prefix is >= 0xE0 and <= 0xEF ? 3
                : 1;

            var trackAt = bytes.AsSpan(titleAt).IndexOf(TrackMarker);
            if (trackAt < 0) break;
            trackAt += titleAt;

            if (trackAt - titleAt > 200)
            {
                search = trackAt;
                continue;
            }

            var title = Encoding.UTF8.GetString(bytes, titleAt, trackAt - titleAt);
            var coverAt = trackAt + TrackMarker.Length;
            var coverWindowEnd = Math.Min(bytes.Length, coverAt + 96);
            var uriAt = bytes.AsSpan(coverAt, coverWindowEnd - coverAt).IndexOf(CoverPrefix);
            if (uriAt < 0)
            {
                search = coverAt;
                continue;
            }
            uriAt += coverAt;

            var uriEnd = uriAt;
            while (uriEnd < bytes.Length && IsUriChar(bytes[uriEnd])) uriEnd++;
            if (uriEnd - uriAt < 10)
            {
                search = coverAt;
                continue;
            }

            var uri = Encoding.UTF8.GetString(bytes, uriAt, uriEnd - uriAt);
            var baseUrl = FindBaseUrl(bytes, uriEnd) ?? ImageBase;

            var next = bytes.AsSpan(markerAt + 1).IndexOf(LocalMarker);
            var recordEnd = next < 0 ? Math.Min(bytes.Length, markerAt + 20000) : markerAt + 1 + next;
            var raw = Encoding.UTF8.GetString(bytes, markerAt, recordEnd - markerAt);

            tracks.Add(new SodaLocalTrack(
                title,
                raw,
                uri,
                baseUrl,
                RequestTime(raw)));

            search = recordEnd;
        }

        return tracks.ToArray();
    }

    private static string? FindBaseUrl(byte[] bytes, int start)
    {
        var end = Math.Min(bytes.Length, start + 64);
        var at = bytes.AsSpan(start, end - start).IndexOf("https://"u8);
        if (at < 0) return null;

        at += start;
        var baseEnd = at;
        while (baseEnd < bytes.Length && bytes[baseEnd] != (byte)'"' && bytes[baseEnd] >= 0x20) baseEnd++;

        var value = Encoding.UTF8.GetString(bytes, at, baseEnd - at);
        return value.EndsWith("/img/", StringComparison.Ordinal) ? value : null;
    }

    private static long RequestTime(string raw)
    {
        var at = raw.IndexOf("\"req_time\":", StringComparison.Ordinal);
        if (at < 0) return 0;

        at += 11;
        var end = at;
        while (end < raw.Length && raw[end] is >= '0' and <= '9') end++;
        return long.TryParse(raw.AsSpan(at, end - at), out var value) ? value : 0;
    }

    private static bool IsAsciiDigits(byte[] bytes, int start, int count)
    {
        if (start < 0 || start + count > bytes.Length) return false;
        for (var index = start; index < start + count; index++)
        {
            if (bytes[index] is < (byte)'0' or > (byte)'9') return false;
        }

        return true;
    }

    private static bool IsUriChar(byte value) =>
        value is >= (byte)'a' and <= (byte)'z' or >= (byte)'A' and <= (byte)'Z' or >= (byte)'0' and <= (byte)'9'
        || value is (byte)'/' or (byte)'-' or (byte)'_' or (byte)'.';

    private static string? LocalCoverUrl(string baseUrl, string uri)
    {
        if (!uri.StartsWith("tos-cn-", StringComparison.Ordinal)) return null;

        var url = baseUrl.EndsWith('/') ? $"{baseUrl}{uri}~c5.jpg" : $"{baseUrl}/{uri}~c5.jpg";
        return IsDouyinImage(url) ? url : null;
    }

    private static string? SearchCoverUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var url = raw.Trim();
        if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            url = "https://" + url[7..];
        }

        if (!IsDouyinImage(url)) return null;

        // 接口给的是 ~c5_375x375.jpg，去掉尺寸段就是汽水原图。
        var marker = url.IndexOf("~c5_", StringComparison.OrdinalIgnoreCase);
        if (marker < 0) return url;

        var dot = url.LastIndexOf('.');
        return dot > marker ? url[..marker] + "~c5" + url[dot..] : url;
    }

    private static bool IsDouyinImage(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var parsed) &&
               parsed.Scheme == Uri.UriSchemeHttps &&
               parsed.Host.EndsWith(".douyinpic.com", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TitleMatches(string source, string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;

        var sourceTitle = source.Trim();
        var candidateTitle = candidate.Trim();
        if (string.Equals(sourceTitle, candidateTitle, StringComparison.OrdinalIgnoreCase)) return true;

        if (!string.Equals(TextKey(sourceTitle), TextKey(candidateTitle), StringComparison.Ordinal)) return false;

        // TextKey 会抹掉括号，后缀单独再比一次，避免把 Live / TV ver. 当成原曲。
        return string.Equals(TitleSuffix(sourceTitle), TitleSuffix(candidateTitle), StringComparison.OrdinalIgnoreCase);
    }

    private static string TitleSuffix(string title)
    {
        var index = title.IndexOfAny(TitleSuffixStart);
        return index < 0 ? string.Empty : title[index..].Trim();
    }

    private static bool ArtistMatches(string? singer, string artistKey)
    {
        if (string.IsNullOrWhiteSpace(singer)) return false;
        return string.Equals(ArtistKey(singer), artistKey, StringComparison.Ordinal);
    }

    private static string ArtistKey(string artist)
    {
        var primary = SplitArtists(artist).FirstOrDefault() ?? string.Empty;
        var alias = primary.IndexOfAny(AliasStart);
        if (alias > 0) primary = primary[..alias];
        return TextKey(primary);
    }

    private static IReadOnlyList<string> SplitArtists(string? artist)
    {
        if (string.IsNullOrWhiteSpace(artist)) return [];
        return artist
            .Split(ArtistSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToArray();
    }

    private static string TextKey(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var builder = new StringBuilder(text.Length);
        foreach (var character in text.Trim().ToLowerInvariant())
        {
            if (char.IsWhiteSpace(character) || char.IsPunctuation(character)) continue;
            builder.Append(character);
        }

        return builder.ToString();
    }

    private static string? StringProperty(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private sealed record SodaLocalTrack(
        string Title,
        string Raw,
        string CoverUri,
        string BaseUrl,
        long RequestTime);
}
