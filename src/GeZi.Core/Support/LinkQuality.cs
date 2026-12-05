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
    /// 直链质量评估。
    /// 同一个文件从不同官方入口取回的直链，CDN 节点、签名有效期、限速策略都可能不同，
    /// 质量差的表现为：下载中途容易 403/断流、单连接速度低。
    /// 这里用一个纯本地的启发式打分来排序候选项：
    /// 分数越高越优先使用。判据全部来自 URL 本身，不发额外请求、不触碰任何风控边界。
    /// </summary>
    public static class LinkQuality
    {
        /// <summary>对一条直链打分。返回负值表示"不可用"。</summary>
        public static int Score(string url)
        {
            if (string.IsNullOrEmpty(url) || url.Length <= 20)
                return -1;

            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri))
                return -1;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                return -1;

            int score = 100;

            string query = uri.Query ?? "";
            if (Contains(query, "auth_key=")) score += 30;
            if (Contains(query, "Expires=")) score += 15;
            if (Contains(query, "Signature=")) score += 15;

            string host = uri.Host ?? "";
            if (HostMatches(host, "quark.cn")) score += 10;
            if (HostMatches(host, "uc.cn")) score += 6;
            if (Contains(host, "cdn")) score += 5;

            string path = uri.AbsolutePath ?? "";
            if (Contains(path, "error") || Contains(path, "denied") || Contains(path, "forbidden"))
                score -= 200;

            if (url.Length < 60) score -= 20;

            return score;
        }

        private static bool HostMatches(string host, string domain)
        {
            return string.Equals(host, domain, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
        }

        private static bool Contains(string haystack, string needle)
        {
            return haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
