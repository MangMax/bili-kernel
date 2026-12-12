// Copyright (c) Richasy. All rights reserved.
// Licensed under the MIT License.

using Bilibili.App.Playeronline.V1;
using Bilibili.App.Playurl.V1;
using Bilibili.App.View.V1;
using Richasy.BiliKernel.Authenticator;
using Richasy.BiliKernel.Bili;
using Richasy.BiliKernel.Bili.Authorization;
using Richasy.BiliKernel.Bili.Media;
using Richasy.BiliKernel.Content;
using Richasy.BiliKernel.Http;
using Richasy.BiliKernel.Models;
using Richasy.BiliKernel.Models.Media;
using Richasy.BiliKernel.Services.Media.Core.Live;
using Richasy.BiliKernel.Services.Media.Core.Models;
using RichasyKernel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Richasy.BiliKernel.Services.Media.Core;

internal sealed class PlayerClient
{
    private const int TripleCoinCount = 2;

    private const string PreviewPlayCheck = "PLAY_PREVIEW";

    private readonly BiliHttpClient _httpClient;
    private readonly BiliAuthenticator _authenticator;
    private readonly IBiliTokenResolver _tokenResolver;

    public PlayerClient(
        BiliHttpClient httpClient,
        BiliAuthenticator authenticator,
        IBiliTokenResolver tokenResolver)
    {
        _httpClient = httpClient;
        _authenticator = authenticator;
        _tokenResolver = tokenResolver;
    }

    public async Task<VideoInformation> GetVideoInformationWithRestAsync(MediaIdentifier video, CancellationToken cancellationToken)
    {
        var response = await GetWebVideoPageResponseAsync(video.Id, cancellationToken).ConfigureAwait(false);
        return response?.View?.ToVideoInformation() ?? throw new KernelException("解析视频元数据失败");
    }

    public async Task<VideoPlayerView> GetVideoPageDetailWithGrpcAsync(MediaIdentifier video, CancellationToken cancellationToken)
    {
        var idType = GetVideoIdType(video.Id, out var videoId);
        if (string.IsNullOrEmpty(idType))
        {
            throw new ArgumentOutOfRangeException(nameof(video), "无法识别的视频 ID");
        }

        var viewReq = new ViewReq();
        if (idType == "av")
        {
            viewReq.Aid = Convert.ToInt64(videoId);
        }
        else if (idType == "bv")
        {
            viewReq.Bvid = videoId;
        }

        viewReq.Fnval = 16;
        var request = BiliHttpClient.CreateRequest(new Uri(BiliApis.Video.DetailGrpc), viewReq);
        _authenticator.AuthorizeGrpcRequest(request);
        var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var responseObj = await BiliHttpClient.ParseAsync(response, ViewReply.Parser).ConfigureAwait(false)
            ?? throw new KernelException("解析视频详情失败");

        IList<VideoSeason>? seasons = default;
        // GRPC 接口中不包含合集信息，需要通过 Web 接口获取.
        if (responseObj.Arc.SeasonId != 0)
        {
            var pageResponse = await GetWebVideoPageResponseAsync(responseObj.Arc.Aid.ToString(), cancellationToken).ConfigureAwait(false);
            seasons = pageResponse.View.ugc_season?.sections?.Select(p => p.ToVideoSeason(pageResponse.View.ugc_season.title)).ToList();
        }

        return responseObj.ToVideoPlayerView(seasons);
    }

    public async Task<VideoPlayerView> GetVideoPageDetailWithRestAsync(MediaIdentifier video, CancellationToken cancellationToken)
    {
        var idType = GetVideoIdType(video.Id, out var videoId);
        if (string.IsNullOrEmpty(idType))
        {
            throw new ArgumentOutOfRangeException(nameof(video), "无法识别的视频 ID");
        }

        var queryParameters = new Dictionary<string, string>();
        if (idType == "av")
        {
            queryParameters.Add("aid", videoId);
        }
        else if (idType == "bv")
        {
            queryParameters.Add("bvid", videoId);
        }

        var pageResponse = await GetWebVideoPageResponseAsync(videoId, cancellationToken).ConfigureAwait(false);
        var progress = await GetWebVideoProgressAsync(pageResponse.View.aid.ToString(), pageResponse.View.cid.ToString(), cancellationToken).ConfigureAwait(false);
        var operation = await GetWebVideoOperationInformationAsync(pageResponse.View.aid.ToString(), cancellationToken).ConfigureAwait(false);
        return pageResponse.ToVideoPlayerView(progress, operation);
    }

    public async Task<DashMediaInformation> GetVideoPlayDetailWithRestAsync(MediaIdentifier video, long cid, CancellationToken cancellationToken)
    {
        var idType = GetVideoIdType(video.Id, out var videoId);
        if (idType == "bv")
        {
            videoId = AvBvConverter.Bv2Av(videoId).ToString();
        }

        var queryParameters = new Dictionary<string, string>
        {
            { "fnver", "0" },
            { "cid", cid.ToString() },
            { "fourk", "1" },
            { "fnval", "4048" },
            { "qn", "64" },
            { "oType", "json" },
            { "avid", videoId },
            { "mid", _tokenResolver.GetToken().UserId.ToString() },
        };

        var request = BiliHttpClient.CreateRequest(HttpMethod.Get, new Uri(BiliApis.Video.PlayInformation));
        _authenticator.AuthorizeRestRequest(request, queryParameters);
        var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var responseObj = await BiliHttpClient.ParseAsync(response, SourceGenerationContext.Default.BiliDataResponsePlayerInformation).ConfigureAwait(false)
            ?? throw new KernelException("解析视频播放详情失败");
        var information = responseObj.Data;
        var isPreview = information.IsPreview == 1;
        if (!isPreview && information.VideoInformation?.Video is not { Count: > 0 })
        {
            // Charging previews can return durl without setting is_preview.
            var page = await GetWebVideoPageResponseAsync(videoId, cancellationToken).ConfigureAwait(false);
            isPreview = page?.View is { is_upower_exclusive: true, is_upower_play: false, is_upower_preview: true };
        }

        return information.ToDashMediaInformation(isPreview: isPreview);
    }

    public async Task<DashMediaInformation> GetVideoPlayDetailWithGrpcAsync(MediaIdentifier video, long cid, CancellationToken cancellationToken)
    {
        var idType = GetVideoIdType(video.Id, out var videoId);
        if (idType == "bv")
        {
            videoId = AvBvConverter.Bv2Av(videoId).ToString();
        }

        var req = new PlayViewReq();
        req.Aid = Convert.ToInt64(videoId);
        req.Cid = cid;
        req.Fnver = 0;
        req.Fnval = 4048;
        req.Fourk = true;
        req.Qn = 112;
        req.PreferCodecType = CodeType.Code264;

        var request = BiliHttpClient.CreateRequest(new Uri(BiliApis.Video.PlayUrl), req);
        _authenticator.AuthorizeGrpcRequest(request);
        var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var responseObj = await BiliHttpClient.ParseAsync(response, PlayViewReply.Parser).ConfigureAwait(false)
            ?? throw new KernelException("解析视频播放详情失败");

        return responseObj.ToDashMediaInformation();
    }

    public async Task<LivePlayerView> GetLivePageDetailAsync(MediaIdentifier live, CancellationToken cancellationToken)
    {
        await _authenticator.InitializeWbiAsync(cancellationToken).ConfigureAwait(false);
        var parameters = new Dictionary<string, string>
        {
            { "room_id", live.Id },
            { "device", "phone" },
            { "web_location", "444.8" },
        };

        var request = BiliHttpClient.CreateRequest(HttpMethod.Get, new Uri(BiliApis.Live.RoomDetail));
        _authenticator.AuthorizeRestRequest(request, parameters, BiliAuthorizeExecutionSettings.CookieOnly(needRID: true));
        var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var responseObj = await BiliHttpClient.ParseAsync(response, SourceGenerationContext.Default.BiliDataResponseLiveRoomDetailResponse).ConfigureAwait(false)
            ?? throw new KernelException("解析直播间详情失败");
        return responseObj.Data.ToLivePlayerView();
    }

    public async Task<LiveMediaInformation> GetLivePlayDetailAsync(MediaIdentifier live, int quality, bool audioOnly, CancellationToken cancellationToken)
    {
        if (_tokenResolver.GetToken() is null)
        {
            // 未登录先走游客旧接口：部分直播间的新接口对游客返回空线路.
            var guest = await GetGuestLivePlayDetailAsync(live, quality, cancellationToken).ConfigureAwait(false);
            if (guest is not null)
            {
                return guest;
            }
        }

        var parameters = new Dictionary<string, string>
        {
            { "room_id", live.Id },
            { "no_playurl", "0" },
            { "qn", quality.ToString() },
            { "codec", "0,1,2" },
            { "dolby", "5" },
            { "format", "0,1,2" },
            { "only_audio", audioOnly ? "1" : "0" },
            { "protocol", "0,1" },
            { "mask", "1" },
            { "panorama", "1" },
        };

        var request = BiliHttpClient.CreateRequest(HttpMethod.Get, new Uri(BiliApis.Live.WebPlayInformation));
        // 这是 web-room 端点：必须按 Web 身份签名。默认的 App 身份会附加 mobi_app/platform=ios，
        // 取回的地址带 pt=ios，部分 CDN 节点对这类签名直接返回 403（AllLive 用 platform=web 从不触发）。
        _authenticator.AuthorizeRestRequest(request, parameters, BiliAuthorizeExecutionSettings.CookieOnly(needCSRF: true));
        var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var responseObj = await BiliHttpClient.ParseAsync(response, SourceGenerationContext.Default.BiliDataResponseLiveAppPlayResponse).ConfigureAwait(false)
            ?? throw new KernelException("解析直播播放详情失败");

        return responseObj.Data.ToLiveMediaInformation();
    }

    private async Task<LiveMediaInformation?> GetGuestLivePlayDetailAsync(MediaIdentifier live, int quality, CancellationToken cancellationToken)
    {
        try
        {
            var parameters = new Dictionary<string, string>
            {
                { "cid", live.Id },
                { "qn", quality.ToString() },
                { "platform", "web" },
            };

            var request = BiliHttpClient.CreateRequest(HttpMethod.Get, new Uri(BiliApis.Live.OldPlayInformation));
            _authenticator.AuthorizeRestRequest(request, parameters, BiliAuthorizeExecutionSettings.CookieOnly());
            var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var responseObj = await BiliHttpClient.ParseAsync(response, SourceGenerationContext.Default.BiliDataResponseLiveOldPlayResponse).ConfigureAwait(false);
            var urls = responseObj?.Data?.Durl?.Select(p => p.Url) ?? [];
            var line = LivePlayUrlMapper.CreateOldLine(urls, quality);
            if (line is null)
            {
                return null;
            }

            return new LiveMediaInformation(
                live.Id,
                [new PlayerFormatInformation(quality, "高清", false, false)],
                [line]);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // 旧接口不可用时回落到新接口，不把游客卡在失败状态.
            return null;
        }
    }

    public async Task<IReadOnlyList<LiveDanmakuInformation>> GetRecentLiveDanmakuAsync(MediaIdentifier live, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(live.Id))
        {
            throw new ArgumentException("直播间标识不能为空", nameof(live));
        }

        var parameters = new Dictionary<string, string>
        {
            { "roomid", live.Id },
        };

        var request = BiliHttpClient.CreateRequest(HttpMethod.Get, new Uri(BiliApis.Live.HistoryDanmaku));
        _authenticator.AuthorizeRestRequest(request, parameters, BiliAuthorizeExecutionSettings.CookieOnly());
        var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var responseObj = await BiliHttpClient.ParseAsync(response, SourceGenerationContext.Default.BiliDataResponseLiveHistoryDanmakuResponse).ConfigureAwait(false);
        if (responseObj is null || !responseObj.IsSuccess())
        {
            throw new KernelException($"获取直播历史弹幕失败：code={responseObj?.Code}，message={responseObj?.Message}");
        }

        return responseObj.Data.ToRecentLiveDanmaku();
    }

    public async Task<IReadOnlyList<LiveTitleItem>> GetLiveTitlesAsync(CancellationToken cancellationToken)
    {
        var result = new List<LiveTitleItem>();
        try
        {
            const int PageSize = 20;
            const int MaxPages = 80;
            for (var page = 1; page <= MaxPages; page++)
            {
                var parameters = new Dictionary<string, string>
                {
                    { "normal", "0" },
                    { "special", "0" },
                    { "keyword", string.Empty },
                    { "had", "0" },
                    { "page", page.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                    { "page_size", PageSize.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                };

                var request = BiliHttpClient.CreateRequest(HttpMethod.Get, new Uri(BiliApis.Live.Titles));
                _authenticator.AuthorizeRestRequest(request, parameters, BiliAuthorizeExecutionSettings.CookieOnly());
                var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using var document = JsonDocument.Parse(json);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !root.TryGetProperty("data", out var data)
                    || data.ValueKind != JsonValueKind.Object
                    || !data.TryGetProperty("list", out var list)
                    || list.ValueKind != JsonValueKind.Array)
                {
                    break;
                }

                var count = 0;
                foreach (var item in list.EnumerateArray())
                {
                    count++;
                    var id = GetOptionalString(item, "identification") ?? GetOptionalString(item, "old_identification");
                    var url = GetOptionalString(item, "web_pic_url") ?? GetOptionalString(item, "url");
                    if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(url))
                    {
                        continue;
                    }

                    result.Add(new LiveTitleItem(
                        id,
                        GetOptionalString(item, "name") ?? string.Empty,
                        url,
                        GetOptionalInt32(item, "width"),
                        GetOptionalInt32(item, "height")));
                }

                if (count < PageSize)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // 头衔只是展示增强：接口失败不影响聊天与播放。
        }

        return result;
    }

    private static string? GetOptionalString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

    private static int GetOptionalInt32(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var number)
                ? number
                : 0;

    public async Task<IReadOnlyList<LiveEmoticonItem>> GetLiveEmoticonsAsync(string roomId, CancellationToken cancellationToken)
    {
        try
        {
            var parameters = new Dictionary<string, string>
            {
                { "platform", "pc" },
                { "room_id", roomId },
            };

            var request = BiliHttpClient.CreateRequest(HttpMethod.Get, new Uri(BiliApis.Live.Emoticons));
            _authenticator.AuthorizeRestRequest(request, parameters, BiliAuthorizeExecutionSettings.CookieOnly());
            var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("data", out var packages)
                || packages.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var result = new List<LiveEmoticonItem>();
            foreach (var package in packages.EnumerateArray())
            {
                if (package.ValueKind != JsonValueKind.Object
                    || !package.TryGetProperty("emoticons", out var emoticons)
                    || emoticons.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var emote in emoticons.EnumerateArray())
                {
                    if (emote.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var text = GetOptionalString(emote, "emoji");
                    var unique = GetOptionalString(emote, "emoticon_unique");
                    var url = GetOptionalString(emote, "url");
                    if (string.IsNullOrEmpty(url) || (string.IsNullOrEmpty(text) && string.IsNullOrEmpty(unique)))
                    {
                        continue;
                    }

                    result.Add(new LiveEmoticonItem(
                        text ?? string.Empty,
                        unique ?? string.Empty,
                        url,
                        GetOptionalInt32(emote, "width"),
                        GetOptionalInt32(emote, "height")));
                }
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // 表情只是展示增强：接口失败不影响聊天与播放。
            return [];
        }
    }

    public async Task<PgcPlayerView> GetPgcPageDetailAsync(string? seasonId, string? episodeId, CancellationToken cancellationToken)
    {
        var parameters = new Dictionary<string, string>
        {
            { "autoplay", "0" },
            { "is_show_all_series", "0" },
        };

        if (!string.IsNullOrEmpty(episodeId))
        {
            parameters.Add("ep_id", episodeId);
        }

        if (!string.IsNullOrEmpty(seasonId))
        {
            parameters.Add("season_id", seasonId);
        }

        var request = BiliHttpClient.CreateRequest(HttpMethod.Get, new Uri(BiliApis.Pgc.SeasonDetail()));
        var settings = BiliAuthorizeExecutionSettings.CookieOnly(BiliApiType.None);
        settings.SkipBuild = true;
        settings.SkipSign = true;
        _authenticator.AuthorizeRestRequest(request, parameters, settings);
        var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var envelope = await BiliHttpClient.ParseAsync(response, SourceGenerationContext.Default.PgcDetailEnvelope).ConfigureAwait(false);
        var detail = envelope?.Content ?? throw new KernelException("解析PGC详情失败");
        return detail.ToPgcPlayerView();
    }

    public async Task<DashMediaInformation> GetPgcPlayDetailAsync(string? cid, string? episodeId, string seasonType, CancellationToken cancellationToken)
    {
        await _authenticator.InitializeWbiAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var content = await RequestPgcPlayInformationAsync(BiliApis.Pgc.PlayInformation(), true, cid, episodeId, seasonType, cancellationToken).ConfigureAwait(false);
            return content.Information.ToDashMediaInformation(content.PlayCheck, content.IsPreview);
        }
        catch (KernelException ex) when (ex.InnerException is HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound } or InvalidDataException)
        {
            // 仅路由缺失或明确的非 DASH 格式回退；不掩盖登录、权限或内容错误。
            var content = await RequestPgcPlayInformationAsync(BiliApis.Pgc.PlayInformationLegacy(), false, cid, episodeId, seasonType, cancellationToken).ConfigureAwait(false);
            return content.Information.ToDashMediaInformation(content.PlayCheck, content.IsPreview);
        }
    }

    public async Task<OnlineViewer> GetOnlineViewerAsync(string aid, string cid, CancellationToken cancellationToken)
    {
        var req = new PlayerOnlineReq
        {
            Aid = Convert.ToInt64(aid),
            Cid = Convert.ToInt64(cid),
            PlayOpen = true
        };
        var request = BiliHttpClient.CreateRequest(new Uri(BiliApis.Video.OnlineViewerCount), req);
        _authenticator.AuthorizeGrpcRequest(request);
        var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var responseObj = await BiliHttpClient.ParseAsync(response, PlayerOnlineReply.Parser).ConfigureAwait(false)
            ?? throw new KernelException("解析在线观看人数失败");
        return new OnlineViewer(Convert.ToInt32(responseObj.TotalNumber), responseObj.TotalText);
    }

    public async Task ToggleVideoLikeAsync(string aid, bool isLike, CancellationToken cancellationToken)
    {
        var parameters = new Dictionary<string, string>
        {
            { "aid", aid },
            { "like", isLike ? "1" : "2" },
        };

        var request = BiliHttpClient.CreateRequest(HttpMethod.Post, new Uri(BiliApis.Video.Like));
        _authenticator.AuthorizeRestRequest(request, parameters, BiliAuthorizeExecutionSettings.CookieOnly(needCSRF: true));
        await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task CoinVideoAsync(string aid, int number, bool alsoLike, CancellationToken cancellationToken)
    {
        var parameters = new Dictionary<string, string>
        {
            { "aid", aid },
            { "multiply", number.ToString() },
        };

        if (alsoLike)
        {
            parameters.Add("select_like", "1");
        }

        var request = BiliHttpClient.CreateRequest(HttpMethod.Post, new Uri(BiliApis.Video.Coin));
        _authenticator.AuthorizeRestRequest(request, parameters, BiliAuthorizeExecutionSettings.CookieOnly(needCSRF: true));
        await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task FavoriteVideoAsync(string aid, IList<string> favoriteIds, IList<string> unfavoriteIds, bool isVideo, CancellationToken cancellationToken)
    {
        var resourceId = isVideo ? "2" : "24";
        var parameters = new Dictionary<string, string>
        {
            { "rid", aid },
            { "type", resourceId },
        };

        if (favoriteIds?.Count > 0)
        {
            parameters.Add("add_media_ids", string.Join(",", favoriteIds));
        }

        if (unfavoriteIds?.Count > 0)
        {
            parameters.Add("del_media_ids", string.Join(",", unfavoriteIds));
        }

        var request = BiliHttpClient.CreateRequest(HttpMethod.Post, new Uri(BiliApis.Video.ModifyFavorite));
        _authenticator.AuthorizeRestRequest(request, parameters, BiliAuthorizeExecutionSettings.CookieOnly(needCSRF: true));
        await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task TripleAsync(string aid, CancellationToken cancellationToken)
    {
        // 三连由点赞与投币两次 Web 调用组成，收藏由调用方按需处理.
        await ToggleVideoLikeAsync(aid, true, cancellationToken).ConfigureAwait(false);
        await CoinVideoAsync(aid, TripleCoinCount, true, cancellationToken).ConfigureAwait(false);
    }

    public async Task ReportProgressAsync(string aid, string cid, int progress, CancellationToken cancellationToken)
    {
        var parameters = new Dictionary<string, string>
        {
            { "aid", aid },
            { "cid", cid },
            { "progress", progress.ToString() },
            { "type", "3" },
        };

        var request = BiliHttpClient.CreateRequest(HttpMethod.Post, new Uri(BiliApis.Video.ProgressReport));
        _authenticator.AuthorizeRestRequest(request, parameters);
        await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task ReportProgressAsync(string aid, string cid, string episodeId, string seasonId, int progress, CancellationToken cancellationToken)
    {
        var parameters = new Dictionary<string, string>
        {
            { "aid", aid },
            { "cid", cid },
            { "epid", episodeId },
            { "sid", seasonId },
            { "progress", progress.ToString() },
            { "type", "4" },
            { "sub_type", "1" },
        };

        var request = BiliHttpClient.CreateRequest(HttpMethod.Post, new Uri(BiliApis.Video.ProgressReport));
        _authenticator.AuthorizeRestRequest(request, parameters);
        await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public async Task<VideoOperationInformation> GetEpisodeOpeartionInformationAsync(string episodeId, CancellationToken cancellationToken)
    {
        var parameters = new Dictionary<string, string>
        {
            { "ep_id", episodeId },
        };

        var request = BiliHttpClient.CreateRequest(HttpMethod.Get, new Uri(BiliApis.Pgc.EpisodeInteraction));
        _authenticator.AuthorizeRestRequest(request, parameters);
        var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var responseObj = await BiliHttpClient.ParseAsync(response, SourceGenerationContext.Default.BiliDataResponseEpisodeInteractionResponse).ConfigureAwait(false);
        return new VideoOperationInformation(episodeId, responseObj.Data.IsLike == 1, responseObj.Data.CoinNumber > 0, responseObj.Data.IsFavorite == 1);
    }

    private static string GetVideoIdType(string id, out string newId)
    {
        newId = null;
        if (id.StartsWith("bv", System.StringComparison.InvariantCultureIgnoreCase))
        {
            newId = id;
            return "bv";
        }
        else
        {
            id = id.ToLowerInvariant().Replace("av", string.Empty);
            if (long.TryParse(id, out _))
            {
                newId = id;
                return "av";
            }
        }

        return string.Empty;
    }

    private static Dictionary<string, string> CreatePgcPlayParameters(string? cid, string? episodeId, string seasonType)
        => new()
        {
            { "fnver", "0" },
            { "cid", cid ?? string.Empty },
            { "fourk", "1" },
            { "fnval", "4048" },
            { "qn", "64" },
            { "oType", "json" },
            { "module", "bangumi" },
            { "season_type", seasonType },
            { "ep_id", episodeId ?? string.Empty },
            { "try_look", "1" },
            { "voice_balance", "1" },
            { "gaia_source", "pre-load" },
            { "web_location", "1315873" },
        };

    private async Task<PgcPlayContent> RequestPgcPlayInformationAsync(string url, bool isV2, string? cid, string? episodeId, string seasonType, CancellationToken cancellationToken)
    {
        await _authenticator.InitializeWbiAsync(cancellationToken).ConfigureAwait(false);
        var parameters = CreatePgcPlayParameters(cid, episodeId, seasonType);
        var request = BiliHttpClient.CreateRequest(HttpMethod.Get, new Uri(url));
        _authenticator.AuthorizeRestRequest(request, parameters, BiliAuthorizeExecutionSettings.CookieAndToken(needRID: true));

        string responseText;
        try
        {
            responseText = await _httpClient.GetStringAsync(request, cancellationToken, ensureSuccess: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            // 不记录异常原文，避免请求 URI 中的 access_key 进入日志.
            LogPgcPlayRequest(request, null, ex is HttpRequestException { StatusCode: { } status } ? status.ToString() : ex.GetType().Name);
            throw new KernelException(ex.Message, ex);
        }

        return isV2
            ? ParsePgcPlayResponse(request, responseText)
            : ParsePgcLegacyPlayResponse(request, responseText);
    }

    private static PgcPlayContent ParsePgcPlayResponse(HttpRequestMessage request, string responseText)
    {
        var responseObj = DeserializePgcResponse(request, responseText, SourceGenerationContext.Default.PgcPlayUrlResponse);
        var playCheck = responseObj.PlayCheck?.PlayDetail;
        LogPgcPlayRequest(request, responseObj.Code, responseObj.Message, playCheck);

        if (!responseObj.IsSuccess())
        {
            throw CreateUnavailableException(responseObj);
        }

        var information = responseObj.Content;
        if (information is null)
        {
            return playCheck == PreviewPlayCheck
                ? new PgcPlayContent(new PlayerInformation(), playCheck, true)
                : throw CreateUnavailableForMissingPlayback(responseObj);
        }

        if (playCheck == PreviewPlayCheck || information.IsPreview == 1)
        {
            return new PgcPlayContent(information, playCheck, true);
        }

        if (information.VideoInformation == null && information.FlvInformation?.Count > 0)
        {
            throw new KernelException("PGC 返回非 DASH 格式", new InvalidDataException());
        }

        if (information.VideoInformation == null)
        {
            throw CreateUnavailableForMissingPlayback(responseObj);
        }

        return new PgcPlayContent(information, playCheck, false);
    }

    private static PgcPlayContent ParsePgcLegacyPlayResponse(HttpRequestMessage request, string responseText)
    {
        var responseObj = DeserializePgcResponse(request, responseText, SourceGenerationContext.Default.BiliResultResponsePlayerInformation);
        LogPgcPlayRequest(request, responseObj.Code, responseObj.Message);

        if (!responseObj.IsSuccess())
        {
            throw CreateUnavailableException(responseObj);
        }

        var information = responseObj.Result;
        return information?.VideoInformation != null
            ? new PgcPlayContent(information, null, false)
            : throw new KernelException("解析PGC播放详情失败");
    }

    private static T DeserializePgcResponse<T>(HttpRequestMessage request, string responseText, JsonTypeInfo<T> typeInfo)
        where T : BiliResponse
    {
        try
        {
            return JsonSerializer.Deserialize(responseText, typeInfo) ?? throw new JsonException();
        }
        catch (JsonException ex)
        {
            LogPgcPlayRequest(request, null, ex.Message);
            throw new KernelException("解析PGC播放详情失败", ex);
        }
    }

    private static PgcPlaybackUnavailableException CreateUnavailableForMissingPlayback(PgcPlayUrlResponse response)
        => response.ViewInfo?.Dialog?.Type == "pay"
            ? new PgcPlaybackUnavailableException(PgcPlaybackUnavailableReason.NotEntitled, response.Code, response.Message)
            : new PgcPlaybackUnavailableException(PgcPlaybackUnavailableReason.ContentUnavailable, response.Code, response.Message);

    private static PgcPlaybackUnavailableException CreateUnavailableException(BiliResponse response)
    {
        var reason = response.Code switch
        {
            -101 => PgcPlaybackUnavailableReason.LoginRequired,
            -403 => PgcPlaybackUnavailableReason.NotEntitled,
            -404 => PgcPlaybackUnavailableReason.ContentUnavailable,
            -10403 => PgcPlaybackUnavailableReason.RegionRestricted,
            _ => throw new KernelException($"PGC 播放请求失败：code={response.Code}，message={response.Message}"),
        };

        return new PgcPlaybackUnavailableException(reason, response.Code, response.Message);
    }

    private static void LogPgcPlayRequest(HttpRequestMessage request, int? code, string? message, string? playCheck = null)
    {
        var hasCookie = request.Headers.Contains("Cookie");
        var hasAppToken = request.RequestUri?.Query.IndexOf("access_key=", StringComparison.Ordinal) >= 0;
        Debug.WriteLine($"[PGC] {request.RequestUri?.AbsolutePath} cookie={hasCookie} app_token={hasAppToken} play_check={playCheck ?? "-"} code={code?.ToString() ?? "-"} message={message ?? "-"}");
    }

    private readonly struct PgcPlayContent(PlayerInformation information, string? playCheck, bool isPreview)
    {
        public PlayerInformation Information { get; } = information;

        public string? PlayCheck { get; } = playCheck;

        public bool IsPreview { get; } = isPreview;
    }

    private async Task<PlayerProgress?> GetWebVideoProgressAsync(string aid, string cid, CancellationToken cancellationToken)
    {
        var queryParameters = new Dictionary<string, string> { ["aid"] = aid, ["cid"] = cid };
        using var wbiRequest = await _authenticator.CreateRestRequestAsync(HttpMethod.Get, new Uri(BiliApis.Video.PlayerWbi), queryParameters, cancellationToken).ConfigureAwait(false);
        try
        {
            using var wbiResponse = await _httpClient.SendAsync(wbiRequest, cancellationToken).ConfigureAwait(false);
            var wbiResponseObj = await BiliHttpClient.ParseAsync(wbiResponse, SourceGenerationContext.Default.BiliDataResponsePlayerWbiResponse).ConfigureAwait(false);
            return wbiResponseObj.Data.ToPlayerProgress();
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex.Message);
        }

        return default;
    }

    /// <summary>
    /// 获取视频章节列表.
    /// </summary>
    /// <param name="video">视频标识符.</param>
    /// <param name="cid">视频分 P 的 cid.</param>
    /// <param name="cancellationToken">取消令牌.</param>
    /// <returns>章节列表，未标记章节时为空集合.</returns>
    /// <remarks>
    /// 章节数据只出现在播放器接口 /x/player/wbi/v2 的 view_points 字段里，
    /// 播放地址接口 /x/player/playurl 不返回该字段，因此必须单独请求.
    /// </remarks>
    public async Task<IReadOnlyList<VideoChapter>> GetWebVideoChaptersAsync(MediaIdentifier video, long cid, CancellationToken cancellationToken)
    {
        var idType = GetVideoIdType(video.Id, out var videoId);
        if (idType == "bv")
        {
            videoId = AvBvConverter.Bv2Av(videoId).ToString();
        }

        var queryParameters = new Dictionary<string, string>
        {
            { "aid", videoId },
            { "cid", cid.ToString() },
        };

        using var request = await _authenticator.CreateRestRequestAsync(HttpMethod.Get, new Uri(BiliApis.Video.PlayerWbi), queryParameters, cancellationToken).ConfigureAwait(false);
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var responseObj = await BiliHttpClient.ParseAsync(response, SourceGenerationContext.Default.BiliDataResponsePlayerWbiResponse).ConfigureAwait(false);
        return responseObj?.Data?.ToVideoChapters() ?? [];
    }

    private async Task<VideoOperationInformation?> GetWebVideoOperationInformationAsync(string aid, CancellationToken cancellationToken)
    {
        await _authenticator.InitializeWbiAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var queryParameters = new Dictionary<string, string>
            {
                { "aid", aid },
            };

            var request = BiliHttpClient.CreateRequest(HttpMethod.Get, new Uri(BiliApis.Video.WebVideoActions));
            _authenticator.AuthorizeRestRequest(request, queryParameters, new BiliAuthorizeExecutionSettings { ApiType = BiliKernel.Models.BiliApiType.Web, ForceNoToken = true, RequireCookie = true, NeedRID = true });
            var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var responseObj = await BiliHttpClient.ParseAsync(response, SourceGenerationContext.Default.BiliDataResponseArchiveRelationResponse).ConfigureAwait(false);
            return responseObj.Data.ToVideoOperationInformation(aid);
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex.Message);
        }

        return default;
    }

    private async Task<VideoPageResponse> GetWebVideoPageResponseAsync(string aid, CancellationToken cancellationToken)
    {
        await _authenticator.InitializeWbiAsync(cancellationToken).ConfigureAwait(false);
        if (aid.StartsWith("bv", StringComparison.OrdinalIgnoreCase))
        {
            aid = AvBvConverter.Bv2Av(aid).ToString();
        }

        var queryParameters = new Dictionary<string, string>
        {
            { "aid", aid },
        };

        var request = BiliHttpClient.CreateRequest(HttpMethod.Get, new Uri(BiliApis.Video.Detail));
        _authenticator.AuthorizeRestRequest(request, queryParameters, new BiliAuthorizeExecutionSettings { ApiType = BiliApiType.Web, ForceNoToken = true, RequireCookie = true, NeedRID = true });
        var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var responseObj = await BiliHttpClient.ParseAsync(response, SourceGenerationContext.Default.BiliDataResponseVideoPageResponse).ConfigureAwait(false);
        return responseObj.Data;
    }
}
