// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU Affero General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU Affero General Public License for more details.
// You should have received a copy of the GNU Affero General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/agpl-3.0>.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.Providers.Shared;

namespace GeZi
{
    /// <summary>
    /// 「为取直链而转存」的临时文件清理。
    /// <para>
    /// 阿里 / 迅雷 / 百度分享**必须转存**才能拿到直链（不像夸克 / UC 可以免转存），
    /// 于是每下一个文件都会在用户自己网盘里留一份副本。这份副本：
    /// </para>
    /// <list type="bullet">
    /// <item>下载**过程中绝不能删** —— CDN 回源时文件没了会 503 洪泛，速度直接崩；</item>
    /// <item>下载**结束后必须删** —— 否则用户网盘里全是垃圾（用户已经明确抱怨过）。</item>
    /// </list>
    /// <para>
    /// 🚨 所以清理点只有一个：任务进入终态（完成 / 失败 / 取消）。
    /// 崩溃或强退来不及清理的，靠启动时扫 <c>GeZi.cleanup.txt</c> 兜底。
    /// </para>
    /// </summary>
    public partial class MainWindow
    {
        /// <summary>转存清理（2026-12-05 收口到 StoredCleanupService；字段与实现都在那边）。</summary>
        private readonly StoredCleanupService _cleanupService;

        // —— 百度适配层（fork 特性，上游 StoredCleanupService 不认识这条规则）——
        // 百度转存文件是续传重取直链的来源：失败/取消时必须保留，只有下载完成
        // （或用户明确删除任务）才删除；启动兜底清扫也绝不能删百度。
        // 服务的公开接口只有 Track/Note/Cleanup(dest)/Sweep，没有「按 dest 看 kind」
        // 也没有「保留」语义，所以这里留一份 dest→item 的影子表做裁决：
        //   · 百度 NoteStored 只记进 item，不进服务的 journal —— 服务的 Sweep
        //     永远看不到百度记录，自然不会误删（与 fork 原来 Sweep 跳过百度等效）；
        //   · 终态双参入口先查影子表：百度未完成 → 保留并留着影子表项，
        //     等续传完成或用户删任务时再删；百度完成 → 本文件直接删；
        //   · 其余四家原样转发服务，记账/journal/崩溃恢复全走上游机制。
        // ⚠️ 配套要求：StoredCleanupService.SweepStaleStoredAsync 最好再加一道
        //    「跳过 PanKind.Baidu」—— 旧版 fork 的 journal 里可能已有百度记录，
        //    本文件 Sweep 前会先把它们从 journal 文件里摘掉（见 StripBaiduJournalRecords），
        //    但若服务已把 journal 读进内存，文件层摘除就拦不住内存里那份。
        private readonly Dictionary<string, DownloadItem> _cleanupItemByDest =
            new Dictionary<string, DownloadItem>(StringComparer.OrdinalIgnoreCase);

        /// <summary>影子表与服务记账的锁：换链回调在线程池线程上也会 NoteStored。</summary>
        private readonly object _cleanupLock = new object();

        private void TrackItemForDest(string dest, DownloadItem item)
        {
            if (string.IsNullOrEmpty(dest) || item == null) return;
            lock (_cleanupLock)
            {
                _cleanupItemByDest[dest] = item;
                _cleanupService.TrackItemForDest(dest, item);
            }
        }

        private void NoteStored(DownloadItem item, PanKind kind, string storedId)
        {
            if (item == null || string.IsNullOrEmpty(storedId)) return;
            lock (_cleanupLock)
            {
                if (kind == PanKind.Baidu)
                {
                    // 百度不进 journal：启动清扫不删、失败保留，靠影子表在
                    // 完成/删任务时删（见上方适配层注释）。
                    item.StoredKind = kind;
                    item.AddStored(storedId);
                    return;
                }
                _cleanupService.NoteStored(item, kind, storedId);
            }
        }

        /// <summary>
        /// 按 dest 记一次转存（续传取链/下载中换链用：那两条路手里没有 DownloadItem）。
        /// 同 dest 已有条目就往它身上累计，没有就建一个只装转存 id 的条目并登记。
        /// </summary>
        private void NoteStoredForDest(string dest, PanKind kind, string storedId)
        {
            if (string.IsNullOrEmpty(dest) || string.IsNullOrEmpty(storedId)) return;
            lock (_cleanupLock)
            {
                DownloadItem item;
                if (!_cleanupItemByDest.TryGetValue(dest, out item) || item == null)
                {
                    item = new DownloadItem { StoredKind = kind, PanKind = kind };
                    _cleanupItemByDest[dest] = item;
                    _cleanupService.TrackItemForDest(dest, item);
                }
                if (kind == PanKind.Baidu)
                {
                    item.StoredKind = kind;
                    item.AddStored(storedId);
                }
                else
                {
                    _cleanupService.NoteStored(item, kind, storedId);
                }
            }
        }

        /// <summary>
        /// 单参入口 = 用户明确删除任务（右键删除/FinishDelete）：五家转存副本都删，
        /// 百度也不再为续传保留。仍尊重「自动清理转存文件」开关。
        /// </summary>
        private Task CleanupStoredForDestAsync(string dest)
            => CleanupStoredForDestCoreAsync(dest, baiduMayDelete: true);

        /// <summary>
        /// 终态入口：<paramref name="completed"/> 为 false（失败/取消/跳过）时
        /// 百度转存文件保留给续传复用，其余四家照常清理。
        /// </summary>
        private Task CleanupStoredForDestAsync(string dest, bool completed)
            => CleanupStoredForDestCoreAsync(dest, baiduMayDelete: completed);

        private async Task CleanupStoredForDestCoreAsync(string dest, bool baiduMayDelete)
        {
            if (string.IsNullOrEmpty(dest)) return;

            DownloadItem item;
            lock (_cleanupLock)
            {
                _cleanupItemByDest.TryGetValue(dest, out item);
            }

            if (item != null && item.StoredKind == PanKind.Baidu && item.StoredIds.Count > 0)
            {
                if (!baiduMayDelete)
                {
                    // 保留影子表项：续传完成或用户删任务时还要靠它找到这批 id。
                    LogDetail("已保留百度网盘转存文件 " + item.StoredIds.Count + " 个，以便续传时复用");
                    return;
                }
                lock (_cleanupLock)
                {
                    DownloadItem cur;
                    if (_cleanupItemByDest.TryGetValue(dest, out cur)
                        && ReferenceEquals(cur, item))
                        _cleanupItemByDest.Remove(dest);
                }
                await CleanupBaiduStoredAsync(item).ConfigureAwait(true);
                return;
            }

            lock (_cleanupLock)
            {
                _cleanupItemByDest.Remove(dest);
            }
            await _cleanupService.CleanupStoredForDestAsync(dest).ConfigureAwait(true);
        }

        /// <summary>
        /// 删百度转存副本（下载完成/用户删任务时）。语义与服务的
        /// CleanupStoredForItemAsync 对齐：先清记账、再看 AutoClean 开关、
        /// 失败只记日志，绝不能把已完成的任务拖成失败。
        /// </summary>
        private async Task CleanupBaiduStoredAsync(DownloadItem item)
        {
            List<string> ids;
            lock (_cleanupLock)
            {
                ids = item.StoredIds.ToList();
                item.StoredIds.Clear();
            }
            if (ids.Count == 0) return;

            // 与 IStoredCleanupHost.AutoClean 同一语义：拿不到设置就当开着。
            if (_settings != null && !_settings.AutoClean)
            {
                LogDetail("已保留网盘转存文件 " + ids.Count + " 个（"
                    + PanUrlParser.DisplayNameOf(PanKind.Baidu) + "，可在设置里关闭自动清理）");
                return;
            }

            IPanProvider provider = ResolveProviderForCleanup(PanKind.Baidu);
            if (provider == null)
            {
                LogDetail("临时转存清理跳过（" + PanUrlParser.DisplayNameOf(PanKind.Baidu) + " 无可用客户端）");
                return;
            }

            try
            {
                await provider.CleanupStoredAsync(ids).ConfigureAwait(true);
                LogDetail("已清理临时转存 " + ids.Count + " 项（" + PanUrlParser.DisplayNameOf(PanKind.Baidu) + "）");
            }
            catch (Exception ex)
            {
                LogDetail("临时转存清理失败（" + PanUrlParser.DisplayNameOf(PanKind.Baidu) + "）: " + ex.Message);
            }
        }

        private async Task SweepStaleStoredAsync()
        {
            StripBaiduJournalRecords();
            await _cleanupService.SweepStaleStoredAsync().ConfigureAwait(true);
        }

        /// <summary>
        /// 启动清扫前把 journal 文件里的百度记录摘掉：旧版 fork 会把百度转存
        /// 写进 GeZi.cleanup.txt，而上游服务的 Sweep 不认识「百度要保留给续传」，
        /// 直接扫会把续传要复用的转存文件删掉。摘掉的记录不回写 —— 百度副本
        /// 本来就靠完成/删任务时清理，journal 里留着只会等来误删。
        /// </summary>
        private void StripBaiduJournalRecords()
        {
            try
            {
                string dir = null;
                try { dir = Path.GetDirectoryName(typeof(MainWindow).Assembly.Location); }
                catch
                {
                    // Assembly.Location 取不到时退回 BaseDirectory，与服务里的 journal 路径算法一致。
                }
                if (string.IsNullOrEmpty(dir)) dir = AppDomain.CurrentDomain.BaseDirectory;
                string path = Path.Combine(dir ?? ".", "GeZi.cleanup.txt");
                if (!File.Exists(path)) return;

                string baiduPrefix = ((int)PanKind.Baidu).ToString() + "|";
                var lines = File.ReadAllLines(path, Encoding.UTF8);
                var kept = lines
                    .Where(l => !((l ?? "").Trim().StartsWith(baiduPrefix, StringComparison.Ordinal)))
                    .ToList();
                if (kept.Count == lines.Length) return;

                LogDetail("启动清扫前已摘除 " + (lines.Length - kept.Count)
                    + " 条百度转存记录（保留给续传复用，不参与启动清理）");
                if (kept.Count == 0)
                    File.Delete(path);
                else
                    File.WriteAllLines(path, kept, Encoding.UTF8);
            }
            catch (Exception ex)
            {
                // 摘除失败不能挡住其余四家的启动清扫；最坏情况是百度旧记录被扫掉，
                // 日志里留痕，续传时重新转存即可恢复。
                LogDetail("摘除百度转存 journal 记录失败: " + ex.Message);
            }
        }

        // —— IStoredCleanupHost：只交出服务真正需要的四样，别的一概不暴露 ——
        IPanProvider IStoredCleanupHost.ResolveProvider(PanKind kind) => ResolveProviderForCleanup(kind);

        bool IStoredCleanupHost.IsLoggedInAny => IsLoggedInAny;

        // 老代码判的是「拿不到设置就当开着」；这条语义必须原样保留（设置读失败时用户没关过开关）。
        bool IStoredCleanupHost.AutoClean => _settings == null || _settings.AutoClean;

        void IStoredCleanupHost.LogDetail(string msg) => LogDetail(msg);

        /// <summary>按网盘分组取一个可用的客户端（优先当前实例 / 缓存实例，最后临时新建）。</summary>
        private IPanProvider ResolveProviderForCleanup(PanKind kind)
        {
            if (_panAccount.OwnProvider != null && _panAccount.ActiveKind == kind) return _panAccount.OwnProvider;

            IPanProvider cached;
            if (_panAccount.ProviderCache != null && _panAccount.ProviderCache.TryGetValue(kind, out cached) && cached != null)
                return cached;

            try { return CreateProviderFor(kind); }
            catch
            {
                // 建不出客户端（没凭证/凭证残缺）就返回 null：调用方按「无可用客户端」跳过清理并记日志。
                return null;
            }
        }
    }
}
