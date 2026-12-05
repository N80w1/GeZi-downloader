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

namespace GeZi.Core.Support
{
    /// <summary>
    /// 下载直链的纯逻辑守卫：列表大小交叉校验与 HTTPS 强制。
    /// 放在 Core 里是为了让引擎与自检共用同一份判据，避免两处慢慢漂移。
    /// </summary>
    public static class DownloadSizeGuard
    {
        /// <summary>
        /// 网盘列表大小与直链探测总长是否冲突。
        /// 任一为 0 表示未知，此时不判冲突（没有可比对的基准）。
        /// </summary>
        public static bool IsMismatch(long expectedSize, long directTotal)
        {
            return expectedSize > 0 && directTotal > 0 && expectedSize != directTotal;
        }

        /// <summary>大小冲突时给用户看的原因（必须含“不一致/预览流”，重试判据据此判终局）。</summary>
        public static string DescribeMismatch(long expectedSize, long directTotal)
        {
            return string.Format(
                "直链总长与网盘列表大小不一致（列表 {0} 字节，直链 {1} 字节），疑似服务端返回了预览流，已停止下载。",
                expectedSize, directTotal);
        }

        /// <summary>直链是否为绝对 HTTPS 地址。</summary>
        public static bool IsHttpsUrl(string url)
        {
            Uri uri;
            return Uri.TryCreate(url, UriKind.Absolute, out uri)
                && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>非 HTTPS 直链的拒绝原因（重试判据据此判终局）。</summary>
        public static string DescribeNonHttps(string url)
        {
            return "直链不是 HTTPS 地址，已拒绝下载（不支持非 HTTPS 直链）。";
        }
    }
}
