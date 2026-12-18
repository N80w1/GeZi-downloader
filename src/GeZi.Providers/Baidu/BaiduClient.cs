// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU Affero General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU Affero General Public License for more details.
//
// You should have received a copy of the GNU Affero General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/agpl-3.0>.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.Core.Models;

namespace GeZi.Providers.Baidu
{
    /// <summary>
    /// 百度网盘客户端。
    /// <para>
    /// 百度分享没有稳定的免转存直链：本实现按用户确认的方案，先把分享文件
    /// 转存到自己网盘的 <c>/GeZi转存/&lt;surl&gt;</c>，再对转存文件取直链。
    /// 转存文件的路径写入 <see cref="DownloadLink.StoredId"/>，上层只在下载
    /// 完成时删除它；失败/取消保留，续传时优先复用已有转存文件。
    /// </para>
    /// </summary>
    public sealed class BaiduClient : IPanProvider
    {
        private readonly HttpClient _http;
        private readonly HttpClientHandler _handler;
        private readonly string _apiBase;
        private readonly string _cookie;

        private string _accountName = "";
        private string _accountId = "";
        private string _avatarUrl = "";
        private string _lastError = "";
        private string _bdstoken = "";
        private string _randsk = "";
        // 会话 Cookie 罐：初始为登录捕获的 Cookie，之后把服务端每次下发的
        // Set-Cookie（BAIDUID/STOKEN/BDCLND 等）合并进来并在后续请求回送。
        // 没有它，分享页会在 pan/passport 之间来回重定向直到超限。
        private readonly Dictionary<string, string> _jar;
        private ShareContext _shareCtx;
        private bool _disposed;

        public BaiduClient(string cookie = null, string apiBase = null)
        {
            _cookie = cookie ?? "";
            _jar = ParseCookiePairs(_cookie);
            _apiBase = string.IsNullOrEmpty(apiBase) ? BaiduConstants.ApiBase : apiBase.TrimEnd('/');
            _handler = new HttpClientHandler
            {
                UseCookies = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            };
            _http = new HttpClient(_handler) { Timeout = TimeSpan.FromSeconds(60) };
        }

        public PanKind Kind
        {
            get { return PanKind.Baidu; }
        }

        public string DisplayName
        {
            get { return "百度网盘"; }
        }

        public PanCapabilities Capabilities
        {
            get
            {
                return new PanCapabilities
                {
                    TransferFree = false,
                    NeedsCaptcha = true,
                    NeedsSignature = false,
                    SupportsPasscode = true,
                    SupportsSubFolder = true,
                    RequiresLogin = true,
                    Note = "分享文件需先转存到自己的网盘再取直链，下载完成后自动删除转存文件；"
                         + "非会员限速严重，个别分享可能要求先在网页版完成验证码。",
                };
            }
        }

        public bool IsLoggedIn
        {
            get { return LooksLikeCompleteBaiduCookie(_cookie); }
        }

        public string AccountName
        {
            get { return _accountName ?? ""; }
        }

        /// <summary>百度账号稳定 id = uinfo 返回的 uk（校验登录态时捕获）。</summary>
        public string AccountId
        {
            get { return _accountId ?? ""; }
        }

        public string AvatarUrl
        {
            get { return _avatarUrl ?? ""; }
        }

        public string LastError
        {
            get { return _lastError ?? ""; }
        }

        /// <summary>
        /// 廉价预检：BDUSS 与 STOKEN 是否都在。只带 BDUSS 时 uinfo 能过，
        /// 但 /api/list、分享页会被判登录态失效——必须在登录捕获阶段就挡住，
        /// 提示重新登录，而不是放行后到处失败。
        /// </summary>
        public static bool LooksLikeCompleteBaiduCookie(string cookie)
        {
            if (string.IsNullOrEmpty(cookie))
                return false;
            var pairs = ParseCookiePairs(cookie);
            string bduss, stoken;
            return pairs.TryGetValue(BaiduConstants.CookieBduss, out bduss)
                && !string.IsNullOrWhiteSpace(bduss)
                && pairs.TryGetValue(BaiduConstants.CookieStoken, out stoken)
                && !string.IsNullOrWhiteSpace(stoken);
        }

        /// <summary>logid = BAIDUID 的 Base64（百度网页接口公共参数）。无 BAIDUID 返回空串。</summary>
        public static string BuildLogId(string cookie)
        {
            string baiduid;
            if (string.IsNullOrEmpty(cookie)
                || !ParseCookiePairs(cookie).TryGetValue(BaiduConstants.CookieBaiduid, out baiduid)
                || string.IsNullOrWhiteSpace(baiduid))
                return "";
            return Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(baiduid));
        }

        /// <summary>百度网页接口公共参数：缺了 /api/list 等接口会回 3xx/errno=-6。</summary>
        public static Dictionary<string, string> BuildCommonParams(string cookie, string bdstoken)
        {
            var d = new Dictionary<string, string>
            {
                { "channel", BaiduConstants.Channel },
                { "web", "1" },
                { "app_id", BaiduConstants.AppId },
                { "clienttype", "0" },
            };
            string logid = BuildLogId(cookie);
            if (!string.IsNullOrEmpty(logid))
                d["logid"] = logid;
            if (!string.IsNullOrEmpty(bdstoken))
                d["bdstoken"] = bdstoken;
            return d;
        }

        public async Task<(bool ok, string nick)> ValidateAsync(CancellationToken cancel = default)
        {
            if (!IsLoggedIn)
            {
                _lastError = string.IsNullOrEmpty(_cookie)
                    ? "百度网盘未登录，请先登录。"
                    : "百度网盘登录态不完整（缺 STOKEN），请重新登录。";
                return (false, "");
            }

            try
            {
                var obj = await RequestJsonAsync(HttpMethod.Get,
                    _apiBase + "/rest/2.0/xpan/nas",
                    Query("method", "uinfo"), null, cancel).ConfigureAwait(false);
                CheckErrno(obj, "校验登录态");

                string nick = PanJson.AsString(PanJson.Get(obj, "baidu_name"))
                    ?? PanJson.AsString(PanJson.Get(obj, "netdisk_name"))
                    ?? PanJson.AsString(PanJson.Get(obj, "nickname"))
                    ?? "";
                _accountName = string.IsNullOrWhiteSpace(nick) ? "百度网盘用户" : nick;
                string uk = PanJson.AsString(PanJson.Get(obj, "uk")) ?? "";
                if (string.IsNullOrEmpty(uk))
                {
                    long ukNum = PanJson.AsLong(PanJson.Get(obj, "uk"));
                    if (ukNum > 0) uk = ukNum.ToString(CultureInfo.InvariantCulture);
                }
                if (!string.IsNullOrEmpty(uk))
                    _accountId = uk;
                _avatarUrl = PanJson.AsString(PanJson.Get(obj, "avatar_url")) ?? "";
                _lastError = "";
                return (true, _accountName);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (QuarkApiException ex)
            {
                _lastError = ex.Message;
                return (false, "");
            }
            catch (Exception)
            {
                _lastError = "百度网盘登录校验失败：网络或服务异常，请稍后重试。";
                return (false, "");
            }
        }

        public async Task<IReadOnlyList<QuarkFileEntry>> ListOwnDirAsync(
            string parentId, CancellationToken cancel = default)
        {
            var entries = await ListOwnEntriesAsync(NormalizeDir(parentId), cancel).ConfigureAwait(false);
            var result = new List<QuarkFileEntry>();
            foreach (var e in entries)
            {
                result.Add(new QuarkFileEntry
                {
                    Fid = e.IsDir ? e.Path : e.FsId.ToString(CultureInfo.InvariantCulture),
                    Name = e.Name,
                    Size = e.Size,
                    IsDir = e.IsDir,
                    Token = e.Path,
                });
            }
            return result;
        }

        public async Task<PanSpaceInfo> GetSpaceAsync(CancellationToken cancel = default)
        {
            try
            {
                EnsureLoggedIn();
                var obj = await RequestJsonAsync(HttpMethod.Get,
                    _apiBase + "/api/quota",
                    Query("checkfree", "1", "checkexpire", "1"), null, cancel).ConfigureAwait(false);
                CheckErrno(obj, "查询容量");
                return new PanSpaceInfo
                {
                    Total = PanJson.AsLong(PanJson.Get(obj, "total")),
                    Used = PanJson.AsLong(PanJson.Get(obj, "used")),
                };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 容量失败不能静默吞成 0：把带 errno 的原因留给界面/日志。
                _lastError = ex.Message;
                return new PanSpaceInfo();
            }
        }

        public async Task<IReadOnlyList<PanFileEntry>> ListShareAsync(
            PanShareRef shareRef, string parentFid, CancellationToken cancel = default)
        {
            EnsureLoggedIn();
            var ctx = await ResolveShareAsync(shareRef, cancel).ConfigureAwait(false);
            string dir = NormalizeDir(parentFid);
            var result = new List<PanFileEntry>();
            bool retried = false;

            for (int page = 1; page <= 200; page++)
            {
                var obj = await FetchShareListRawAsync(ctx, dir, page, cancel).ConfigureAwait(false);
                int errno = PanJson.AsInt(PanJson.Get(obj, "errno"));
                if (errno != 0)
                {
                    if (!retried && NeedsVerify(obj) && shareRef != null
                        && !string.IsNullOrEmpty(shareRef.Passcode) && !ctx.Verified)
                    {
                        await VerifyShareAsync(ctx, shareRef.Passcode, cancel).ConfigureAwait(false);
                        retried = true;
                        page--;
                        continue;
                    }
                    CheckErrnoShare(obj, shareRef, ctx);
                }

                var list = PanJson.AsArray(PanJson.Get(obj, "list"));
                if (list == null || list.Length == 0)
                    break;

                foreach (var item in list)
                {
                    var d = PanJson.AsDict(item);
                    if (d == null) continue;
                    long fsId = PanJson.AsLong(PanJson.Get(d, "fs_id"));
                    string name = PanJson.AsString(PanJson.Get(d, "server_filename"))
                        ?? PanJson.AsString(PanJson.Get(d, "filename")) ?? "";
                    string path = PanJson.AsString(PanJson.Get(d, "path")) ?? "";
                    if (string.IsNullOrEmpty(path))
                        path = JoinPath(dir, name);
                    bool isDir = PanJson.AsInt(PanJson.Get(d, "isdir")) == 1;
                    result.Add(new PanFileEntry
                    {
                        Fid = isDir ? path : (fsId > 0 ? fsId.ToString(CultureInfo.InvariantCulture) : path),
                        Name = name,
                        Size = PanJson.AsLong(PanJson.Get(d, "size")),
                        IsDir = isDir,
                        Token = isDir ? fsId.ToString(CultureInfo.InvariantCulture) : path,
                        Md5 = PanJson.AsString(PanJson.Get(d, "md5")),
                    });
                }

                if (list.Length < BaiduConstants.SharePageSize)
                    break;
            }

            return result;
        }

        public async Task<IReadOnlyList<DownloadLink>> GetShareDownloadLinksAsync(
            PanShareRef shareRef, IList<PanFileEntry> files, CancellationToken cancel = default)
        {
            EnsureLoggedIn();
            var result = new List<DownloadLink>();
            if (files == null || files.Count == 0)
                return result;

            var ctx = await ResolveShareAsync(shareRef, cancel).ConfigureAwait(false);
            string targetDir = BaiduConstants.TransferRoot + "/" + SanitizePathSegment(ctx.Surl);
            await EnsureDirAsync(BaiduConstants.TransferRoot, cancel).ConfigureAwait(false);
            await EnsureDirAsync(targetDir, cancel).ConfigureAwait(false);

            var existing = await ListOwnEntriesAsync(targetDir, cancel).ConfigureAwait(false);
            var missing = new List<long>();
            foreach (var file in files)
            {
                if (file == null || file.IsDir) continue;
                if (FindExisting(existing, file) != null) continue;
                long fsId;
                if (!long.TryParse(file.Fid, NumberStyles.Integer, CultureInfo.InvariantCulture, out fsId) || fsId <= 0)
                    throw new QuarkApiException("百度网盘分享文件缺少文件 ID，无法转存。");
                if (!missing.Contains(fsId))
                    missing.Add(fsId);
            }

            if (missing.Count > 0)
                await TransferAsync(ctx, missing, targetDir, cancel).ConfigureAwait(false);

            for (int attempt = 0; attempt < 60; attempt++)
            {
                existing = await ListOwnEntriesAsync(targetDir, cancel).ConfigureAwait(false);
                bool allFound = true;
                foreach (var file in files)
                {
                    if (file == null || file.IsDir) continue;
                    if (FindExisting(existing, file) == null)
                    {
                        allFound = false;
                        break;
                    }
                }
                if (allFound)
                    break;
                if (attempt < 59)
                    await Task.Delay(1000, cancel).ConfigureAwait(false);
            }

            foreach (var file in files)
            {
                if (file == null || file.IsDir) continue;
                var entry = FindExisting(existing, file);
                if (entry == null)
                {
                    throw new QuarkApiException("百度网盘转存后未找到文件「"
                        + EffectiveName(file) + "」，请稍后重试。");
                }
                var meta = await GetDlinkAsync(entry.FsId, cancel).ConfigureAwait(false);
                result.Add(new DownloadLink
                {
                    Fid = file.Fid,
                    DownloadUrl = meta.Url,
                    Name = string.IsNullOrEmpty(file.Name) ? entry.Name : file.Name,
                    Size = file.Size > 0 ? file.Size : (meta.Size > 0 ? meta.Size : entry.Size),
                    Md5 = !string.IsNullOrEmpty(file.Md5) ? file.Md5
                        : (!string.IsNullOrEmpty(entry.Md5) ? entry.Md5 : meta.Md5),
                    StoredId = entry.Path,
                });
            }

            return result;
        }

        public async Task<IReadOnlyList<DownloadLink>> GetOwnDownloadLinksAsync(
            IList<PanFileEntry> files, CancellationToken cancel = default)
        {
            EnsureLoggedIn();
            var result = new List<DownloadLink>();
            if (files == null || files.Count == 0)
                return result;

            foreach (var file in files)
            {
                if (file == null || file.IsDir) continue;
                long fsId = await ResolveOwnFsIdAsync(file, cancel).ConfigureAwait(false);
                var meta = await GetDlinkAsync(fsId, cancel).ConfigureAwait(false);
                result.Add(new DownloadLink
                {
                    Fid = file.Fid,
                    DownloadUrl = meta.Url,
                    Name = file.Name,
                    Size = file.Size > 0 ? file.Size : meta.Size,
                    Md5 = !string.IsNullOrEmpty(file.Md5) ? file.Md5 : meta.Md5,
                });
            }
            return result;
        }

        public async Task CleanupStoredAsync(IList<string> storedIds, CancellationToken cancel = default)
        {
            try
            {
                var paths = await ResolveStoredPathsAsync(storedIds, cancel).ConfigureAwait(false);
                await DeletePathsAsync(paths, false, cancel).ConfigureAwait(false);
            }
            catch
            {
                // 清理失败只影响网盘里多留一份转存文件，不能反过来把下载任务判失败。
            }
        }

        public async Task DeleteFilesAsync(IList<string> fileIds, CancellationToken cancel = default)
        {
            EnsureLoggedIn();
            if (fileIds == null || fileIds.Count == 0)
                return;
            var paths = await ResolveStoredPathsAsync(fileIds, cancel).ConfigureAwait(false);
            if (paths.Count == 0)
                throw new QuarkApiException("百度网盘删除失败：未找到要删除的文件。");
            await DeletePathsAsync(paths, true, cancel).ConfigureAwait(false);
        }

        public async Task<ShareProbeResult> ProbeShareAsync(
            PanShareRef shareRef, CancellationToken cancel = default)
        {
            if (shareRef == null || string.IsNullOrEmpty(shareRef.ShareId))
                return new ShareProbeResult { Status = ShareProbeStatus.Unknown, Reason = "分享 ID 为空" };

            try
            {
                var ctx = await ResolveShareAsync(shareRef, cancel).ConfigureAwait(false);
                var obj = await FetchShareListRawAsync(ctx, "/", 1, cancel).ConfigureAwait(false);
                CheckErrnoShare(obj, shareRef, ctx);
                return new ShareProbeResult { Status = ShareProbeStatus.Alive };
            }
            catch (QuarkApiException ex)
            {
                if (ex.Message != null && ex.Message.IndexOf("登录态已失效", StringComparison.Ordinal) >= 0)
                    return new ShareProbeResult { Status = ShareProbeStatus.Unknown, Reason = ex.Message };
                return new ShareProbeResult { Status = ShareProbeStatus.Invalid, Reason = ex.Message };
            }
            catch (Exception)
            {
                return new ShareProbeResult { Status = ShareProbeStatus.Unknown, Reason = "网络没通，暂时判断不了" };
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            try { _http.Dispose(); } catch { /* 释放失败无后果，进程级资源随退出回收 */ }
            try { _handler.Dispose(); } catch { /* 同上 */ }
        }

        // ---------------- 分享解析 / 转存 ----------------

        private async Task<ShareContext> ResolveShareAsync(PanShareRef shareRef, CancellationToken cancel)
        {
            if (shareRef == null || string.IsNullOrEmpty(shareRef.ShareId))
                throw new QuarkApiException("百度网盘分享链接无效：缺少分享 ID。");

            if (_shareCtx != null && _shareCtx.RefId == shareRef.ShareId
                && (string.IsNullOrEmpty(shareRef.Passcode) || _shareCtx.Verified))
                return _shareCtx;

            string surl = NormalizeSurl(shareRef.ShareId);
            string url = shareRef.ShareId.StartsWith("1", StringComparison.Ordinal)
                ? _apiBase + "/s/" + Uri.EscapeDataString(shareRef.ShareId)
                : _apiBase + "/share/init?surl=" + Uri.EscapeDataString(surl);
            var page = await GetTextWithUrlAsync(url, cancel).ConfigureAwait(false);
            string html = page.Text;

            string shareId, uk;
            ParseSharePage(html, out shareId, out uk);

            if (string.IsNullOrEmpty(shareId) || string.IsNullOrEmpty(uk))
            {
                // Cookie 不全时分享页会跳到 passport 登录页，不能误报链接无效。
                if (page.FinalUrl.IndexOf("passport.baidu.com", StringComparison.OrdinalIgnoreCase) >= 0
                    || LooksLikeLoginPage(html))
                    throw new QuarkApiException("百度网盘登录态不完整，请重新登录百度网盘后再解析分享。");
                if (html.IndexOf("验证码", StringComparison.Ordinal) >= 0)
                    throw new QuarkApiException("百度网盘要求输入验证码，请先在网页版打开这个分享完成验证，再回来解析。");
                throw new QuarkApiException("百度网盘分享链接无效或已失效。");
            }

            var ctx = new ShareContext
            {
                RefId = shareRef.ShareId,
                ShareId = shareId,
                Surl = surl,
                Uk = uk,
                Verified = false,
            };

            if (!string.IsNullOrEmpty(shareRef.Passcode))
            {
                await VerifyShareAsync(ctx, shareRef.Passcode, cancel).ConfigureAwait(false);
            }
            else if (html.IndexOf("请输入提取码", StringComparison.Ordinal) >= 0)
            {
                throw new QuarkApiException("该百度网盘分享需要提取码，请在链接后面带上提取码（或填在提取码框）。");
            }

            _shareCtx = ctx;
            return ctx;
        }

        private async Task VerifyShareAsync(ShareContext ctx, string passcode, CancellationToken cancel)
        {
            string bdstoken = await GetBdstokenAsync(cancel).ConfigureAwait(false);
            var obj = await RequestJsonAsync(HttpMethod.Post,
                _apiBase + "/share/verify",
                Query("shareid", ctx.ShareId, "uk", ctx.Uk, "channel", "chunlei",
                    "web", "1", "app_id", "250528", "bdstoken", bdstoken),
                new Dictionary<string, string>
                {
                    { "pwd", passcode ?? "" },
                    { "vcode", "" },
                    { "vcode_str", "" },
                }, cancel).ConfigureAwait(false);

            int errno = PanJson.AsInt(PanJson.Get(obj, "errno"));
            if (errno != 0)
            {
                string msg = GetMessage(obj);
                if (errno == -6)
                    throw new QuarkApiException("百度网盘登录态已失效，请重新登录。");
                if (IsCaptcha(errno, msg))
                    throw new QuarkApiException("百度网盘要求输入验证码，请先在网页版打开这个分享完成验证，再回来解析。");
                if (errno == -12 || msg.IndexOf("提取码", StringComparison.Ordinal) >= 0
                    || msg.IndexOf("密码", StringComparison.Ordinal) >= 0)
                    throw new QuarkApiException("百度网盘分享提取码错误。");
                throw new QuarkApiException("百度网盘分享提取码校验失败（errno=" + errno + "）"
                    + (string.IsNullOrEmpty(msg) ? "。" : "：" + msg));
            }
            ctx.Verified = true;
        }

        private async Task<object> FetchShareListRawAsync(ShareContext ctx, string dir, int page,
            CancellationToken cancel)
        {
            var query = Query("shareid", ctx.ShareId, "uk", ctx.Uk, "order", "other", "desc", "1",
                "showempty", "0", "web", "1", "page", page.ToString(CultureInfo.InvariantCulture),
                "num", BaiduConstants.SharePageSize.ToString(CultureInfo.InvariantCulture));
            // 根目录必须带 root=1，子目录才带 dir；根目录带 dir=/ 会被判参数错误。
            if (string.IsNullOrEmpty(dir) || dir == "/")
                query["root"] = "1";
            else
                query["dir"] = dir;
            return await RequestJsonAsync(HttpMethod.Get,
                _apiBase + "/share/list", query, null, cancel).ConfigureAwait(false);
        }

        private async Task TransferAsync(ShareContext ctx, List<long> fsIds, string targetDir,
            CancellationToken cancel)
        {
            string bdstoken = await GetBdstokenAsync(cancel).ConfigureAwait(false);
            string fsidlist = "[" + string.Join(",", fsIds.Select(
                x => x.ToString(CultureInfo.InvariantCulture)).ToArray()) + "]";
            var obj = await RequestJsonAsync(HttpMethod.Post,
                _apiBase + "/share/transfer",
                Query("shareid", ctx.ShareId, "from", ctx.Uk, "ondup", "newcopy",
                    "async", "1", "bdstoken", bdstoken),
                new Dictionary<string, string>
                {
                    { "fsidlist", fsidlist },
                    { "path", targetDir },
                }, cancel).ConfigureAwait(false);
            CheckErrno(obj, "转存分享文件");
        }

        private async Task EnsureDirAsync(string path, CancellationToken cancel)
        {
            if (string.IsNullOrEmpty(path) || path == "/")
                return;
            string bdstoken = await GetBdstokenAsync(cancel).ConfigureAwait(false);
            var obj = await RequestJsonAsync(HttpMethod.Post,
                _apiBase + "/api/create",
                Query("isdir", "1", "path", path, "bdstoken", bdstoken),
                null, cancel).ConfigureAwait(false);
            int errno = PanJson.AsInt(PanJson.Get(obj, "errno"));
            if (errno == 0 || errno == -8)
                return;
            CheckErrno(obj, "创建转存目录");
        }

        // ---------------- 自有网盘 ----------------

        private async Task<List<BaiduEntry>> ListOwnEntriesAsync(string dir, CancellationToken cancel)
        {
            EnsureLoggedIn();
            var result = new List<BaiduEntry>();
            for (int page = 1; page <= 200; page++)
            {
                var obj = await RequestJsonAsync(HttpMethod.Get,
                    _apiBase + "/api/list",
                    Query("dir", dir, "order", "name", "desc", "0", "showempty", "0",
                        "web", "1", "page", page.ToString(CultureInfo.InvariantCulture),
                        "num", BaiduConstants.OwnPageSize.ToString(CultureInfo.InvariantCulture)),
                    null, cancel).ConfigureAwait(false);
                CheckErrno(obj, "读取我的网盘");
                var list = PanJson.AsArray(PanJson.Get(obj, "list"));
                if (list == null || list.Length == 0)
                    break;
                foreach (var item in list)
                {
                    var d = PanJson.AsDict(item);
                    if (d == null) continue;
                    string name = PanJson.AsString(PanJson.Get(d, "server_filename"))
                        ?? PanJson.AsString(PanJson.Get(d, "filename")) ?? "";
                    string path = PanJson.AsString(PanJson.Get(d, "path")) ?? "";
                    if (string.IsNullOrEmpty(path))
                        path = JoinPath(dir, name);
                    result.Add(new BaiduEntry
                    {
                        FsId = PanJson.AsLong(PanJson.Get(d, "fs_id")),
                        Path = path,
                        Name = name,
                        Size = PanJson.AsLong(PanJson.Get(d, "size")),
                        IsDir = PanJson.AsInt(PanJson.Get(d, "isdir")) == 1,
                        Md5 = PanJson.AsString(PanJson.Get(d, "md5")),
                    });
                }
                if (list.Length < BaiduConstants.OwnPageSize)
                    break;
            }
            return result;
        }

        private async Task<DlinkResult> GetDlinkAsync(long fsId, CancellationToken cancel)
        {
            var obj = await RequestJsonAsync(HttpMethod.Get,
                _apiBase + "/rest/2.0/xpan/multimedia",
                Query("method", "filemetas",
                    "fsids", "[" + fsId.ToString(CultureInfo.InvariantCulture) + "]",
                    "dlink", "1", "web", "1"),
                null, cancel).ConfigureAwait(false);
            CheckErrno(obj, "获取下载直链");
            var list = PanJson.AsArray(PanJson.Get(obj, "list"));
            if (list == null || list.Length == 0)
                throw new QuarkApiException("百度网盘未返回下载直链，请稍后重试。");
            var d = PanJson.AsDict(list[0]);
            string url = d == null ? "" : (PanJson.AsString(PanJson.Get(d, "dlink")) ?? "");
            if (string.IsNullOrEmpty(url))
                throw new QuarkApiException("百度网盘未返回下载直链，请稍后重试。");
            if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                url = "https://" + url.Substring("http://".Length);
            return new DlinkResult
            {
                Url = url,
                Size = d == null ? 0 : PanJson.AsLong(PanJson.Get(d, "size")),
                Md5 = d == null ? null : PanJson.AsString(PanJson.Get(d, "md5")),
                Path = d == null ? "" : (PanJson.AsString(PanJson.Get(d, "path")) ?? ""),
            };
        }

        private async Task<long> ResolveOwnFsIdAsync(PanFileEntry file, CancellationToken cancel)
        {
            long fsId;
            if (long.TryParse(file.Fid, NumberStyles.Integer, CultureInfo.InvariantCulture, out fsId) && fsId > 0)
                return fsId;

            string path = !string.IsNullOrEmpty(file.Fid) && file.Fid.StartsWith("/", StringComparison.Ordinal)
                ? file.Fid
                : (file.Token ?? "");
            if (path.StartsWith("/", StringComparison.Ordinal))
            {
                var entries = await ListOwnEntriesAsync(ParentDir(path), cancel).ConfigureAwait(false);
                foreach (var e in entries)
                {
                    if (string.Equals(e.Path, path, StringComparison.Ordinal))
                        return e.FsId;
                }
                string name = LastPathSegment(path);
                foreach (var e in entries)
                {
                    if (string.Equals(e.Name, name, StringComparison.Ordinal))
                        return e.FsId;
                }
            }
            throw new QuarkApiException("百度网盘文件缺少文件 ID，无法取直链。");
        }

        private async Task<List<string>> ResolveStoredPathsAsync(IList<string> ids, CancellationToken cancel)
        {
            var paths = new List<string>();
            if (ids == null)
                return paths;
            foreach (string id in ids)
            {
                if (string.IsNullOrEmpty(id)) continue;
                if (id.StartsWith("/", StringComparison.Ordinal))
                {
                    if (!paths.Contains(id)) paths.Add(id);
                    continue;
                }
                long fsId;
                if (long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out fsId) && fsId > 0)
                {
                    try
                    {
                        var meta = await GetDlinkAsync(fsId, cancel).ConfigureAwait(false);
                        if (!string.IsNullOrEmpty(meta.Path) && meta.Path.StartsWith("/", StringComparison.Ordinal)
                            && !paths.Contains(meta.Path))
                            paths.Add(meta.Path);
                    }
                    catch
                    {
                        // 解析不到路径就跳过这一项；删除入口会在 paths 为空时明确报错。
                    }
                }
            }
            return paths;
        }

        private async Task DeletePathsAsync(List<string> paths, bool throwOnError, CancellationToken cancel)
        {
            if (paths == null || paths.Count == 0)
                return;
            string bdstoken = await GetBdstokenAsync(cancel).ConfigureAwait(false);
            var obj = await RequestJsonAsync(HttpMethod.Post,
                _apiBase + "/api/filemanager",
                Query("opera", "delete", "async", "2", "bdstoken", bdstoken),
                new Dictionary<string, string>
                {
                    { "filelist", PanJson.Serialize(paths.ToArray()) },
                }, cancel).ConfigureAwait(false);
            int errno = PanJson.AsInt(PanJson.Get(obj, "errno"));
            if (errno != 0 && throwOnError)
                CheckErrno(obj, "删除网盘文件");
        }

        // ---------------- HTTP / 错误映射 ----------------

        private async Task<string> GetBdstokenAsync(CancellationToken cancel)
        {
            if (!string.IsNullOrEmpty(_bdstoken))
                return _bdstoken;
            var obj = await RequestJsonAsync(HttpMethod.Get,
                _apiBase + "/api/gettemplatevariable",
                Query("fields", "[\"bdstoken\"]"), null, cancel).ConfigureAwait(false);
            CheckErrno(obj, "获取操作凭证");
            string token = PanJson.AsString(PanJson.GetPath(obj, "result", "bdstoken"))
                ?? PanJson.AsString(PanJson.Get(obj, "bdstoken")) ?? "";
            if (string.IsNullOrEmpty(token))
                throw new QuarkApiException("百度网盘未取到操作凭证，请重新登录后重试。");
            _bdstoken = token;
            return _bdstoken;
        }

        private async Task<object> RequestJsonAsync(HttpMethod method, string url,
            Dictionary<string, string> query, Dictionary<string, string> form, CancellationToken cancel)
        {
            // 所有 pan.baidu.com 接口统一补网页公共参数（显式传的同名参数优先）。
            var merged = BuildCommonParams(BuildCookieHeader(), _bdstoken);
            if (query != null)
            {
                foreach (var kv in query)
                    merged[kv.Key] = kv.Value;
            }
            var result = await SendAsync(method, url, merged, form, cancel, false).ConfigureAwait(false);
            if (result.Status == 401 || result.Status == 403 || (result.Status >= 300 && result.Status < 400))
                throw new QuarkApiException("百度网盘登录态已失效，请重新登录。");
            if (result.Status >= 400)
                throw new QuarkApiException("百度网盘接口返回 HTTP " + result.Status + "，请稍后重试。");
            var obj = PanJson.Deserialize(result.Text);
            if (obj == null)
            {
                if (LooksLikeLoginPage(result.Text))
                    throw new QuarkApiException("百度网盘登录态已失效，请重新登录。");
                throw new QuarkApiException("百度网盘接口返回了无法解析的内容，请稍后重试。");
            }
            return obj;
        }

        private async Task<string> GetTextAsync(string url, CancellationToken cancel)
        {
            var result = await SendAsync(HttpMethod.Get, url, null, null, cancel, true).ConfigureAwait(false);
            return result.Text ?? "";
        }

        private async Task<HttpResult> GetTextWithUrlAsync(string url, CancellationToken cancel)
        {
            return await SendAsync(HttpMethod.Get, url, null, null, cancel, true).ConfigureAwait(false);
        }

        /// <summary>
        /// 从分享页 HTML 提取 shareid/uk：优先解析 yunData.setData 的 JSON，
        /// 抠不到再退回旧正则（老分享页形态）。
        /// </summary>
        public static void ParseSharePage(string html, out string shareId, out string uk)
        {
            shareId = "";
            uk = "";
            if (string.IsNullOrEmpty(html))
                return;
            var m = Regex.Match(html, @"yunData\.setData\s*\(\s*(\{.*?\})\s*\)\s*;",
                RegexOptions.Singleline);
            if (m.Success)
            {
                var obj = PanJson.Deserialize(m.Groups[1].Value);
                if (obj != null)
                {
                    shareId = PanJson.AsString(PanJson.Get(obj, "shareid")) ?? "";
                    uk = PanJson.AsString(PanJson.Get(obj, "uk")) ?? "";
                    if (string.IsNullOrEmpty(shareId))
                    {
                        long sid = PanJson.AsLong(PanJson.Get(obj, "shareid"));
                        if (sid > 0) shareId = sid.ToString(CultureInfo.InvariantCulture);
                    }
                    if (string.IsNullOrEmpty(uk))
                    {
                        long u = PanJson.AsLong(PanJson.Get(obj, "uk"));
                        if (u > 0) uk = u.ToString(CultureInfo.InvariantCulture);
                    }
                }
            }
            if (string.IsNullOrEmpty(shareId))
                shareId = MatchFirst(html,
                    "\"shareid\"\\s*:\\s*\"?(\\d+)\"?",
                    "(?<![A-Za-z0-9_])shareid\\s*[:=]\\s*\"?(\\d+)\"?");
            if (string.IsNullOrEmpty(uk))
                uk = MatchFirst(html,
                    "\"uk\"\\s*:\\s*\"?(\\d+)\"?",
                    "(?<![A-Za-z0-9_])uk\\s*[:=]\\s*\"?(\\d+)\"?");
        }

        private async Task<HttpResult> SendAsync(HttpMethod method, string url,
            Dictionary<string, string> query, Dictionary<string, string> form,
            CancellationToken cancel, bool followRedirects)
        {
            string full = BuildUrl(url, query);
            for (int redirect = 0; redirect <= 5; redirect++)
            {
                using (var req = new HttpRequestMessage(method, full))
                {
                    req.Headers.TryAddWithoutValidation("User-Agent", BaiduConstants.ApiUserAgent);
                    req.Headers.TryAddWithoutValidation("Referer", BaiduConstants.Referer);
                    req.Headers.TryAddWithoutValidation("Origin", BaiduConstants.Origin);
                    req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
                    string cookie = BuildCookieHeader();
                    if (!string.IsNullOrEmpty(cookie))
                        req.Headers.TryAddWithoutValidation("Cookie", cookie);
                    if (form != null)
                        req.Content = new FormUrlEncodedContent(form);

                    using (var resp = await _http.SendAsync(req, cancel).ConfigureAwait(false))
                    {
                        string text = resp.Content == null
                            ? ""
                            : await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        IEnumerable<string> setCookies;
                        if (resp.Headers.TryGetValues("Set-Cookie", out setCookies))
                            CaptureSetCookies(setCookies);

                        int status = (int)resp.StatusCode;
                        string location = resp.Headers.Location == null ? "" : resp.Headers.Location.ToString();
                        if (followRedirects && status >= 300 && status < 400 && !string.IsNullOrEmpty(location))
                        {
                            full = new Uri(new Uri(full), location).ToString();
                            continue;
                        }
                        return new HttpResult { Status = status, Text = text ?? "", Location = location, FinalUrl = full };
                    }
                }
            }
            throw new QuarkApiException("百度网盘分享链接重定向次数过多，请重新复制链接。");
        }

        /// <summary>把服务端下发的全部 Set-Cookie 合并进会话罐（重定向每跳回送最新值）。</summary>
        private void CaptureSetCookies(IEnumerable<string> setCookies)
        {
            foreach (string header in setCookies)
            {
                if (string.IsNullOrEmpty(header)) continue;
                string first = header.Split(';')[0].Trim();
                int eq = first.IndexOf('=');
                if (eq <= 0) continue;
                string name = first.Substring(0, eq).Trim();
                string value = first.Substring(eq + 1).Trim();
                if (name.Length == 0) continue;
                if (value.Length == 0 || string.Equals(value, "deleted", StringComparison.OrdinalIgnoreCase))
                    _jar.Remove(name);
                else
                    _jar[name] = value;
            }
            string randsk;
            if (_jar.TryGetValue(BaiduConstants.CookieBdclnd, out randsk))
                _randsk = randsk;
        }

        private string BuildCookieHeader()
        {
            var parts = new List<string>();
            foreach (var kv in _jar)
            {
                if (!string.IsNullOrEmpty(kv.Key))
                    parts.Add(kv.Key + "=" + (kv.Value ?? ""));
            }
            return string.Join("; ", parts.ToArray());
        }

        private static Dictionary<string, string> ParseCookiePairs(string cookie)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(cookie))
                return d;
            foreach (var part in cookie.Split(';'))
            {
                string p = part.Trim();
                int eq = p.IndexOf('=');
                if (eq <= 0) continue;
                string k = p.Substring(0, eq).Trim();
                string v = p.Substring(eq + 1).Trim();
                if (k.Length > 0)
                    d[k] = v;
            }
            return d;
        }

        private void EnsureLoggedIn()
        {
            if (!IsLoggedIn)
                throw new QuarkApiException(string.IsNullOrEmpty(_cookie)
                    ? "百度网盘未登录，请先登录。"
                    : "百度网盘登录态不完整（缺 STOKEN），请重新登录。");
        }

        private static void CheckErrno(object obj, string action)
        {
            int errno = PanJson.AsInt(PanJson.Get(obj, "errno"));
            if (errno == 0)
                return;
            string msg = GetMessage(obj);
            if (errno == -6)
                throw new QuarkApiException("百度网盘登录态已失效，请重新登录。");
            if (IsCaptcha(errno, msg))
                throw new QuarkApiException("百度网盘要求输入验证码，请先在网页版完成验证，再回来重试。");
            if (msg.IndexOf("提取码", StringComparison.Ordinal) >= 0
                || msg.IndexOf("密码", StringComparison.Ordinal) >= 0)
                throw new QuarkApiException("百度网盘分享提取码错误或需要提取码。");
            if (errno == -9)
                throw new QuarkApiException("百度网盘分享链接已失效，或文件不存在。");
            throw new QuarkApiException("百度网盘" + action + "失败（errno=" + errno + "）"
                + (string.IsNullOrEmpty(msg) ? "。" : "：" + msg));
        }

        private static void CheckErrnoShare(object obj, PanShareRef shareRef, ShareContext ctx)
        {
            int errno = PanJson.AsInt(PanJson.Get(obj, "errno"));
            if (errno == 0)
                return;
            string msg = GetMessage(obj);
            if (errno == -6)
                throw new QuarkApiException("百度网盘登录态已失效，请重新登录。");
            if (IsCaptcha(errno, msg))
                throw new QuarkApiException("百度网盘要求输入验证码，请先在网页版打开这个分享完成验证，再回来解析。");
            if (errno == -12 || msg.IndexOf("提取码", StringComparison.Ordinal) >= 0
                || msg.IndexOf("密码", StringComparison.Ordinal) >= 0)
            {
                if (shareRef == null || string.IsNullOrEmpty(shareRef.Passcode))
                    throw new QuarkApiException("该百度网盘分享需要提取码，请在链接后面带上提取码（或填在提取码框）。");
                throw new QuarkApiException("百度网盘分享提取码错误。");
            }
            if (errno == -9)
                throw new QuarkApiException("百度网盘分享链接已失效，或文件不存在。");
            throw new QuarkApiException("百度网盘读取分享失败（errno=" + errno + "）"
                + (string.IsNullOrEmpty(msg) ? "。" : "：" + msg));
        }

        private static bool NeedsVerify(object obj)
        {
            int errno = PanJson.AsInt(PanJson.Get(obj, "errno"));
            string msg = GetMessage(obj);
            return errno == -12
                || msg.IndexOf("提取码", StringComparison.Ordinal) >= 0
                || msg.IndexOf("密码", StringComparison.Ordinal) >= 0;
        }

        private static bool IsCaptcha(int errno, string msg)
        {
            return errno == -62
                || (msg != null && msg.IndexOf("验证码", StringComparison.Ordinal) >= 0)
                || (msg != null && msg.IndexOf("captcha", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static string GetMessage(object obj)
        {
            return PanJson.AsString(PanJson.Get(obj, "show_msg"))
                ?? PanJson.AsString(PanJson.Get(obj, "errmsg"))
                ?? PanJson.AsString(PanJson.Get(obj, "msg"))
                ?? PanJson.AsString(PanJson.Get(obj, "message"))
                ?? "";
        }

        private static bool LooksLikeLoginPage(string text)
        {
            if (string.IsNullOrEmpty(text))
                return false;
            return text.IndexOf("passport.baidu.com", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("登录百度", StringComparison.Ordinal) >= 0
                || text.IndexOf("请登录", StringComparison.Ordinal) >= 0;
        }

        // ---------------- 小工具 ----------------

        private static Dictionary<string, string> Query(params string[] kv)
        {
            var d = new Dictionary<string, string>();
            for (int i = 0; i + 1 < kv.Length; i += 2)
                d[kv[i]] = kv[i + 1] ?? "";
            return d;
        }

        private static string BuildUrl(string url, Dictionary<string, string> query)
        {
            if (query == null || query.Count == 0)
                return url;
            var parts = new List<string>();
            foreach (var kv in query)
                parts.Add(Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value ?? ""));
            return url + (url.IndexOf('?') >= 0 ? "&" : "?") + string.Join("&", parts.ToArray());
        }

        private static string MatchFirst(string text, params string[] patterns)
        {
            if (string.IsNullOrEmpty(text))
                return "";
            foreach (string pattern in patterns)
            {
                var m = Regex.Match(text, pattern, RegexOptions.IgnoreCase);
                if (m.Success)
                    return m.Groups[1].Value;
            }
            return "";
        }

        private static string NormalizeSurl(string shareId)
        {
            if (!string.IsNullOrEmpty(shareId) && shareId.Length > 1
                && shareId.StartsWith("1", StringComparison.Ordinal))
                return shareId.Substring(1);
            return shareId ?? "";
        }

        private static string NormalizeDir(string parent)
        {
            if (string.IsNullOrEmpty(parent) || parent == "0")
                return "/";
            return parent.StartsWith("/", StringComparison.Ordinal) ? parent : "/" + parent;
        }

        private static string JoinPath(string dir, string name)
        {
            if (string.IsNullOrEmpty(name))
                return NormalizeDir(dir);
            string d = NormalizeDir(dir);
            return d == "/" ? "/" + name : d.TrimEnd('/') + "/" + name;
        }

        private static string ParentDir(string path)
        {
            if (string.IsNullOrEmpty(path))
                return "/";
            int idx = path.TrimEnd('/').LastIndexOf('/');
            return idx <= 0 ? "/" : path.Substring(0, idx);
        }

        private static string LastPathSegment(string path)
        {
            if (string.IsNullOrEmpty(path))
                return "";
            string p = path.TrimEnd('/');
            int idx = p.LastIndexOf('/');
            return idx >= 0 ? p.Substring(idx + 1) : p;
        }

        private static string EffectiveName(PanFileEntry file)
        {
            if (file == null)
                return "";
            if (!string.IsNullOrEmpty(file.Name))
                return file.Name;
            return LastPathSegment(file.Token);
        }

        private static BaiduEntry FindExisting(List<BaiduEntry> existing, PanFileEntry file)
        {
            string name = EffectiveName(file);
            if (string.IsNullOrEmpty(name) || existing == null)
                return null;
            BaiduEntry fallback = null;
            foreach (var e in existing)
            {
                if (e.IsDir) continue;
                if (!string.Equals(e.Name, name, StringComparison.Ordinal)) continue;
                if (file.Size <= 0 || e.Size == file.Size)
                    return e;
                if (fallback == null)
                    fallback = e;
            }
            return file.Size > 0 ? null : fallback;
        }

        private static string SanitizePathSegment(string value)
        {
            if (string.IsNullOrEmpty(value))
                return "share";
            var chars = new List<char>();
            foreach (char c in value)
            {
                if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')
                    || (c >= '0' && c <= '9') || c == '_' || c == '-')
                    chars.Add(c);
            }
            return chars.Count == 0 ? "share" : new string(chars.ToArray());
        }

        private sealed class ShareContext
        {
            public string RefId = "";
            public string ShareId = "";
            public string Surl = "";
            public string Uk = "";
            public bool Verified;
        }

        private sealed class BaiduEntry
        {
            public long FsId;
            public string Path = "";
            public string Name = "";
            public long Size;
            public bool IsDir;
            public string Md5;
        }

        private sealed class DlinkResult
        {
            public string Url = "";
            public long Size;
            public string Md5;
            public string Path = "";
        }

        private sealed class HttpResult
        {
            public int Status;
            public string Text = "";
            public string Location = "";
            public string FinalUrl = "";
        }
    }
}
