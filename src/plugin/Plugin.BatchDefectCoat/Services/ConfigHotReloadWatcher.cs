using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Plugin.BatchDefectCoat.Services
{
    /// <summary>配置文件监听类型，用于通知界面按类别重新加载。</summary>
    public enum ConfigWatchKind
    {
        /// <summary>主参数 XML 文件。</summary>
        ParamsXml,
        /// <summary>分类规则及关联分类器 JSON 文件组。</summary>
        ClassifierJson
    }

    /// <summary>单个监听目标：实际文件路径与所属配置类别。</summary>
    public sealed class ConfigWatchTarget
    {
        public ConfigWatchTarget(string filePath, ConfigWatchKind kind)
        {
            FilePath = filePath;
            Kind = kind;
        }

        public string FilePath { get; }
        public ConfigWatchKind Kind { get; }
    }

    /// <summary>
    /// 配置文件热加载监听服务。
    /// 集中管理监听目标、防抖定时器和文件指纹；只负责在文件真实变化时通知调用方，
    /// 不包含 JSON/XML 解析和界面逻辑。自身保存后的指纹由 MarkSaved 同步，避免回环重载。
    /// </summary>
    public sealed class ConfigHotReloadWatcher : IDisposable
    {
        private const int DebounceMilliseconds = 300;

        private readonly object sync = new object();
        private readonly Dictionary<string, ConfigWatchKind> targetKinds = new Dictionary<string, ConfigWatchKind>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> knownSnapshots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, bool> pendingChanges = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        private readonly List<FileSystemWatcher> watchers = new List<FileSystemWatcher>();
        private Timer debounceTimer;
        private bool disposed;

        /// <summary>文件内容发生真实变化时触发；回调线程不是 UI 线程，调用方自行调度。</summary>
        public event Action<ConfigWatchKind> Changed;

        /// <summary>重建监听目标集合。已有路径保留此前记录的指纹，新路径以当前文件状态作为基线。</summary>
        public void UpdateTargets(IEnumerable<ConfigWatchTarget> targets)
        {
            lock (sync)
            {
                if (disposed) return;
                DisposeWatchersLocked();
                targetKinds.Clear();
                pendingChanges.Clear();
                if (targets != null)
                {
                    foreach (ConfigWatchTarget target in targets)
                    {
                        if (target == null || string.IsNullOrWhiteSpace(target.FilePath)) continue;
                        string fullPath = SafeFullPath(target.FilePath);
                        if (string.IsNullOrWhiteSpace(fullPath)) continue;
                        if (!targetKinds.ContainsKey(fullPath))
                            targetKinds[fullPath] = target.Kind;
                        if (!knownSnapshots.ContainsKey(fullPath))
                            knownSnapshots[fullPath] = Snapshot(fullPath);
                    }
                }
                foreach (KeyValuePair<string, ConfigWatchKind> pair in targetKinds.ToList())
                    CreateWatcherLocked(pair.Key, pair.Value);
            }
        }

        /// <summary>插件自身保存配置文件后调用，记录最新指纹以忽略随后到达的文件事件。</summary>
        public void MarkSaved(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return;
            string fullPath = SafeFullPath(filePath);
            if (string.IsNullOrWhiteSpace(fullPath)) return;
            lock (sync)
            {
                if (disposed) return;
                knownSnapshots[fullPath] = Snapshot(fullPath);
            }
        }

        private void CreateWatcherLocked(string filePath, ConfigWatchKind kind)
        {
            try
            {
                string directory = Path.GetDirectoryName(filePath);
                string fileName = Path.GetFileName(filePath);
                if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(fileName)) return;

                // 目标目录尚未创建时监听最近已存在的父目录，并递归等待目录和文件出现。
                string watchDirectory = directory;
                bool recursive = false;
                while (!Directory.Exists(watchDirectory))
                {
                    DirectoryInfo parent = Directory.GetParent(watchDirectory);
                    if (parent == null) return;
                    watchDirectory = parent.FullName;
                    recursive = true;
                }

                FileSystemWatcher watcher = new FileSystemWatcher(watchDirectory, fileName)
                {
                    IncludeSubdirectories = recursive,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
                    EnableRaisingEvents = true
                };
                string expectedPath = filePath;
                watcher.Changed += (s, e) => OnFileEvent(e.FullPath, expectedPath);
                watcher.Created += (s, e) => OnFileEvent(e.FullPath, expectedPath);
                watcher.Deleted += (s, e) => OnFileEvent(e.FullPath, expectedPath);
                watcher.Renamed += (s, e) =>
                {
                    OnFileEvent(e.OldFullPath, expectedPath);
                    OnFileEvent(e.FullPath, expectedPath);
                };
                watcher.Error += (s, e) => OnWatcherError(kind);
                watchers.Add(watcher);
            }
            catch
            {
                // 无权限或路径非法时不抛异常，监听缺失由后续重新对齐目标兜底。
            }
        }

        private void OnFileEvent(string fullPath, string expectedPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath)) return;
            if (!string.Equals(SafeFullPath(fullPath), expectedPath, StringComparison.OrdinalIgnoreCase)) return;
            lock (sync)
            {
                if (disposed || !targetKinds.ContainsKey(expectedPath)) return;
                pendingChanges[expectedPath] = true;
                if (debounceTimer == null)
                    debounceTimer = new Timer(OnDebounceElapsed, null, DebounceMilliseconds, Timeout.Infinite);
                else
                    debounceTimer.Change(DebounceMilliseconds, Timeout.Infinite);
            }
        }

        private void OnWatcherError(ConfigWatchKind kind)
        {
            // 缓冲区溢出等错误意味着可能漏事件：将全部目标标记为待校验并短延迟触发。
            lock (sync)
            {
                if (disposed) return;
                foreach (string path in targetKinds.Keys)
                    pendingChanges[path] = true;
                if (debounceTimer == null)
                    debounceTimer = new Timer(OnDebounceElapsed, null, 50, Timeout.Infinite);
                else
                    debounceTimer.Change(50, Timeout.Infinite);
            }
        }

        private void OnDebounceElapsed(object state)
        {
            List<ConfigWatchKind> changedKinds = new List<ConfigWatchKind>();
            lock (sync)
            {
                if (disposed) return;
                foreach (string path in pendingChanges.Keys.ToList())
                {
                    if (!targetKinds.TryGetValue(path, out ConfigWatchKind kind)) continue;
                    string snapshot = Snapshot(path);
                    if (knownSnapshots.TryGetValue(path, out string known) &&
                        string.Equals(known, snapshot, StringComparison.Ordinal))
                        continue;
                    knownSnapshots[path] = snapshot;
                    if (!changedKinds.Contains(kind))
                        changedKinds.Add(kind);
                }
                pendingChanges.Clear();
            }

            Action<ConfigWatchKind> handler = Changed;
            if (handler == null) return;
            foreach (ConfigWatchKind kind in changedKinds)
            {
                try { handler(kind); }
                catch { }
            }
        }

        /// <summary>文件指纹只取长度和最后写入时间，足够区分外部修改和自身保存。</summary>
        public static string Snapshot(string filePath)
        {
            try
            {
                FileInfo info = new FileInfo(filePath);
                if (!info.Exists) return "missing";
                return info.Length.ToString() + "|" + info.LastWriteTimeUtc.Ticks.ToString();
            }
            catch
            {
                return "error";
            }
        }

        private static string SafeFullPath(string path)
        {
            try { return Path.GetFullPath(path); }
            catch { return path; }
        }

        private void DisposeWatchersLocked()
        {
            foreach (FileSystemWatcher watcher in watchers)
            {
                try
                {
                    watcher.EnableRaisingEvents = false;
                    watcher.Dispose();
                }
                catch { }
            }
            watchers.Clear();
        }

        public void Dispose()
        {
            lock (sync)
            {
                if (disposed) return;
                disposed = true;
                DisposeWatchersLocked();
                if (debounceTimer != null)
                {
                    debounceTimer.Dispose();
                    debounceTimer = null;
                }
                pendingChanges.Clear();
                targetKinds.Clear();
            }
        }
    }
}
