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

namespace GeZi.Providers.Baidu
{
    /// <summary>百度网盘接口常量。所有业务接口只走 pan.baidu.com 的 HTTPS 入口。</summary>
    public static class BaiduConstants
    {
        public const string ApiBase = "https://pan.baidu.com";
        public const string LoginUrl = "https://pan.baidu.com/";
        public const string TransferRoot = "/GeZi转存";

        public const string CookieBduss = "BDUSS";
        public const string CookieStoken = "STOKEN";
        public const string CookieBaiduid = "BAIDUID";
        public const string CookiePtoken = "PTOKEN";
        public const string CookieBdclnd = "BDCLND";

        /// <summary>百度网页接口公共参数（缺了 /api/list 等接口会回 3xx/-6）。</summary>
        public const string Channel = "chunlei";
        public const string AppId = "250528";

        public const string ApiUserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
            "(KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

        /// <summary>百度 PCS 直链要求的下载 UA（与网页接口 UA 不同）。</summary>
        public const string DownloadUserAgent = "pan.baidu.com";

        public const string Referer = "https://pan.baidu.com/";
        public const string Origin = "https://pan.baidu.com";

        public const int OwnPageSize = 1000;
        public const int SharePageSize = 100;
    }
}
