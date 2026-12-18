// GeZi 鸽子下载器
// Copyright (C) 2026 GeZi contributors
// SPDX-License-Identifier: AGPL-3.0-or-later
//
// 默认取流实现：走 Windows 自带的 SChannel（HttpWebRequest）。
// 这是绝大多数直链（夸克、阿里、迅雷）的正确选择，行为与原 bezzad 一致。

using System;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Support;

namespace GeZi.DownloadEngine.Transport
{
    /// <summary>
    /// 基于 <see cref="HttpWebRequest"/> 的取流实现（SChannel）。
    /// 重定向手动跟随：跨主机时剥掉 Cookie / Referer / Origin，避免凭证被带到新主机。
    /// </summary>
    public sealed class HttpChunkTransport : IChunkTransport
    {
        /// <summary>共享单例（无状态）。</summary>
        public static readonly HttpChunkTransport Instance = new HttpChunkTransport();

        private const int MaxRedirects = 5;

        /// <inheritdoc />
        public string Name
        {
            get { return "http"; }
        }

        /// <inheritdoc />
        public async Task<ChunkResponse> OpenAsync(ChunkRequest request, CancellationToken cancel)
        {
            if (request == null) throw new ArgumentNullException("request");

            Uri originalUri;
            if (!Uri.TryCreate(request.Url, UriKind.Absolute, out originalUri))
                throw new InvalidOperationException("下载直链不是有效地址，已拒绝下载。");

            Uri currentUri = originalUri;
            for (int redirect = 0; ; redirect++)
            {
                HttpWebRequest req = CreateRequest(request, currentUri, originalUri);
                using (cancel.Register(() => { try { req.Abort(); } catch { /* 取消回调可能落在请求已结束之后，此时 Abort 可能抛；取消本身已经生效。 */ } }))
                {
                    WebResponse resp;
                    try
                    {
                        resp = await req.GetResponseAsync().ConfigureAwait(false);
                    }
                    catch (WebException ex)
                    {
                        var errHttp = ex.Response as HttpWebResponse;
                        if (errHttp == null || !IsRedirect((int)errHttp.StatusCode)
                            || string.IsNullOrEmpty(errHttp.Headers["Location"]))
                            throw;
                        resp = errHttp;
                    }

                    var http = resp as HttpWebResponse;
                    int status = http != null ? (int)http.StatusCode : 200;
                    if (http != null && IsRedirect(status))
                    {
                        string location = http.Headers["Location"];
                        try { resp.Close(); } catch { /* 重定向响应体不用读，关闭失败只影响连接复用，不影响跟随重定向。 */ }
                        if (string.IsNullOrEmpty(location))
                            throw new InvalidOperationException("下载直链重定向缺少目标地址，已停止下载。");
                        if (redirect >= MaxRedirects)
                            throw new InvalidOperationException("下载直链重定向次数过多，已停止下载。");
                        Uri next;
                        if (!Uri.TryCreate(currentUri, location, out next))
                            throw new InvalidOperationException("下载直链重定向地址无效，已停止下载。");
                        if (!string.Equals(next.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException("下载直链重定向到非 HTTPS 地址，已拒绝下载。");
                        currentUri = next;
                        continue;
                    }

                    var result = new ChunkResponse();
                    result.Stream = resp.GetResponseStream();
                    result.StatusCode = status;

                    if (http != null)
                    {
                        string range = http.Headers["Content-Range"];
                        if (!string.IsNullOrEmpty(range))
                        {
                            int slash = range.IndexOf('/');
                            int dash = range.IndexOf('-');
                            if (dash > 0)
                            {
                                string startTxt = range.Substring(0, dash).Trim();
                                int sp = startTxt.IndexOf(' ');
                                if (sp >= 0) startTxt = startTxt.Substring(sp + 1).Trim();
                                long v;
                                if (long.TryParse(startTxt, out v)) result.ContentRangeStart = v;
                            }
                            if (slash > 0 && slash + 1 < range.Length)
                            {
                                long v;
                                if (long.TryParse(range.Substring(slash + 1).Trim(), out v))
                                    result.ContentRangeTotal = v;
                            }
                        }
                        result.ETag = http.Headers["ETag"];
                        result.LastModified = http.Headers["Last-Modified"];
                    }

                    // 只读诊断：记一条活跃连接，ChunkResponse.Dispose 里配对减掉。
                    ConnectionCounter.OnOpened();
                    result.Counted = true;
                    return result;
                }
            }
        }

        private static HttpWebRequest CreateRequest(ChunkRequest request, Uri uri, Uri originalUri)
        {
            bool includeSensitive = SameHost(uri, originalUri);
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(uri);
            req.Method = "GET";
            req.AllowAutoRedirect = false;
            req.AutomaticDecompression = DecompressionMethods.None;
            req.KeepAlive = true;
            int wantLimit = request.ConnectionLimit > 0 ? request.ConnectionLimit : 64;
            if (req.ServicePoint.ConnectionLimit < wantLimit)
            {
                req.ServicePoint.ConnectionLimit = wantLimit;
            }
            req.ServicePoint.Expect100Continue = false;
            req.Timeout = request.TimeoutMs;
            req.ReadWriteTimeout = request.TimeoutMs;

            NetworkOptions.ApplyTo(req);

            if (!string.IsNullOrEmpty(request.UserAgent)) req.UserAgent = request.UserAgent;
            if (includeSensitive && !string.IsNullOrEmpty(request.Referer)) req.Referer = request.Referer;
            if (includeSensitive && !string.IsNullOrEmpty(request.Cookie)) req.Headers["Cookie"] = request.Cookie;
            if (includeSensitive && !string.IsNullOrEmpty(request.Origin)) req.Headers["Origin"] = request.Origin;
            if (!string.IsNullOrEmpty(request.IfRange)) req.Headers["If-Range"] = request.IfRange;

            if (request.ExtraHeaders != null)
            {
                foreach (var kv in request.ExtraHeaders)
                {
                    if (string.IsNullOrEmpty(kv.Key)) continue;
                    if (string.Equals(kv.Key, "Host", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(kv.Key, "Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(kv.Key, "Range", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.Equals(kv.Key, "If-Range", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!includeSensitive && IsSensitiveHeader(kv.Key)) continue;
                    req.Headers[kv.Key] = kv.Value;
                }
            }

            if (request.End >= request.Start)
                req.AddRange(request.Start, request.End);
            else if (request.Start > 0)
                req.AddRange(request.Start);

            return req;
        }

        private static bool IsRedirect(int status)
        {
            return status == 301 || status == 302 || status == 303 || status == 307 || status == 308;
        }

        private static bool SameHost(Uri a, Uri b)
        {
            return string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSensitiveHeader(string key)
        {
            return string.Equals(key, "Cookie", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "Referer", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "Origin", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "Authorization", StringComparison.OrdinalIgnoreCase);
        }
    }
}
