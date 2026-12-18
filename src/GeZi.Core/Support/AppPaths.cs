// GeZi 鸽子下载器
// Copyright (C) 2026 GeZi contributors
// SPDX-License-Identifier: AGPL-3.0-or-later
//
// 运行时路径统一入口：程序只往安装目录写文件。
// 数据放 data 子目录，临时文件放 data/temp，默认下载放 Downloads。

using System;
using System.IO;

namespace GeZi.Core.Support
{
    /// <summary>
    /// 安装目录内的运行时路径。旧版 %LOCALAPPDATA% 数据只在首次运行时读取并复制过来，
    /// 之后所有写入都落在安装目录；安装目录不可写时由启动层弹窗退出，不回退到系统盘。
    /// </summary>
    public static class AppPaths
    {
        private static bool _initialized;

        /// <summary>程序安装目录（exe 所在目录）。</summary>
        public static string InstallDir
        {
            get { return AppDomain.CurrentDomain.BaseDirectory ?? ""; }
        }

        /// <summary>程序数据目录：安装目录下的 data。</summary>
        public static string DataDir
        {
            get { EnsureInitialized(); return Path.Combine(InstallDir, "data"); }
        }

        /// <summary>临时文件目录：data/temp。</summary>
        public static string TempDir
        {
            get { EnsureInitialized(); return Path.Combine(InstallDir, "data", "temp"); }
        }

        /// <summary>默认下载目录：安装目录下的 Downloads。</summary>
        public static string DownloadsDir
        {
            get { EnsureInitialized(); return Path.Combine(InstallDir, "Downloads"); }
        }

        /// <summary>启动期路径初始化失败原因；null 表示可正常写入安装目录。</summary>
        public static string StartupError { get; private set; }

        /// <summary>建目录、探测可写性、把进程临时目录指向 data/temp，并迁移旧数据。</summary>
        public static void Initialize()
        {
            if (_initialized) return;
            _initialized = true;
            try
            {
                if (string.IsNullOrEmpty(InstallDir))
                    throw new IOException("无法确定程序安装目录");

                Directory.CreateDirectory(Path.Combine(InstallDir, "data"));
                Directory.CreateDirectory(Path.Combine(InstallDir, "data", "temp"));
                Directory.CreateDirectory(Path.Combine(InstallDir, "Downloads"));
                ProbeWritable(Path.Combine(InstallDir, "data"));
                ProbeWritable(Path.Combine(InstallDir, "data", "temp"));
                ProbeWritable(Path.Combine(InstallDir, "Downloads"));

                Environment.SetEnvironmentVariable("TMP", Path.Combine(InstallDir, "data", "temp"));
                Environment.SetEnvironmentVariable("TEMP", Path.Combine(InstallDir, "data", "temp"));

                MigrateLegacyData();
            }
            catch (Exception ex)
            {
                StartupError = ex.Message;
            }
        }

        private static void EnsureInitialized()
        {
            if (!_initialized) Initialize();
        }

        private static void ProbeWritable(string dir)
        {
            string probe = Path.Combine(dir, ".write-probe-" + Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
        }

        private static void MigrateLegacyData()
        {
            string dataDir = Path.Combine(InstallDir, "data");
            string localAppData = "";
            try { localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData); } catch { /* 取不到旧目录就不迁移，不影响安装目录内运行 */ }

            string[] sources =
            {
                InstallDir,
                string.IsNullOrEmpty(localAppData) ? "" : Path.Combine(localAppData, "鸽子下载"),
                string.IsNullOrEmpty(localAppData) ? "" : Path.Combine(localAppData, "GeZi")
            };
            string[] fileNames =
            {
                "GeZi.config.xml",
                "GeZi.state.json",
                "GeZi.favorites.json",
                "GeZi.advisor.json",
                "GeZi.log",
                "secret.key"
            };

            foreach (string source in sources)
            {
                if (string.IsNullOrEmpty(source)) continue;
                foreach (string fileName in fileNames)
                    CopyIfMissing(Path.Combine(source, fileName), Path.Combine(dataDir, fileName));
                CopyDirectoryIfMissing(Path.Combine(source, "accounts"), Path.Combine(dataDir, "accounts"));
            }
        }

        private static void CopyIfMissing(string source, string target)
        {
            try
            {
                if (File.Exists(target) || !File.Exists(source)) return;
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.Copy(source, target, false);
            }
            catch { /* 单个文件迁移失败不阻断启动，旧数据仍在原处可手动拷贝 */ }
        }

        private static void CopyDirectoryIfMissing(string source, string target)
        {
            try
            {
                if (!Directory.Exists(source)) return;
                Directory.CreateDirectory(target);
                foreach (string file in Directory.GetFiles(source))
                    CopyIfMissing(file, Path.Combine(target, Path.GetFileName(file)));
                foreach (string dir in Directory.GetDirectories(source))
                    CopyDirectoryIfMissing(dir, Path.Combine(target, Path.GetFileName(dir)));
            }
            catch { /* 目录迁移失败不阻断启动，理由同 CopyIfMissing */ }
        }
    }
}
