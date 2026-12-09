# SodaCover

汽水音乐封面解析库。优先读本机 `LunaCacheV2\entries.db`，没命中再走免登录搜索接口，返回可下载的专辑原图 URL。

不依赖次元电台，不读播放器进程，不需要登录。

## 用法

```csharp
using SodaCover;

using var resolver = new SodaCoverResolver();

var cover = await resolver.ResolveAsync("Bravely You", "Lia (りあ)");
Console.WriteLine(cover?.Url);
Console.WriteLine(cover?.Source); // LocalCache / Search
```

只想查本机缓存，不发请求：

```csharp
var cover = resolver.ResolveLocal("Bravely You", "Lia (りあ)");
```

指定缓存路径或接口：

```csharp
var resolver = new SodaCoverResolver(new SodaCoverOptions
{
    CachePath = @"D:\SodaMusic\LunaCacheV2\entries.db",
    SearchEndpoints = new[] { "https://itapi.top/api/qsyy" },
    SearchTimeout = TimeSpan.FromSeconds(15),
    Log = Console.WriteLine
});
```

## 解析顺序

1. 本机缓存：按歌名和歌手匹配 `entries.db` 里的 `disabled³` 曲目记录，取 `req_time` 最新的那条；封面用 `album.url_cover.uri` + `~c5.jpg` 拼原图。
2. 免登录搜索：按歌名和 `n=1..8` 逐个查 `itapi.top`，失败再查 `api.sk89.cn`；匹配标题和主歌手后，把 `~c5_375x375.jpg` 去掉尺寸段。
3. 都没有返回 `null`，由调用方决定继续用 QQ、酷狗或播放器原图。

## 注意

- `LunaCacheV2\entries.db` 是汽水客户端的内部缓存格式，客户端升级可能改字段；解析失败会返回 `null`，不会抛异常。
- 搜索接口是第三方免登录接口，不是汽水官方 API，可能限流或失效。
- 只接受 `https` 且域名以 `.douyinpic.com` 结尾的封面。
- 本库只负责汽水封面；QQ 音乐、酷狗兜底由调用方自己做。

## License

Apache-2.0，见 `LICENSE`。
