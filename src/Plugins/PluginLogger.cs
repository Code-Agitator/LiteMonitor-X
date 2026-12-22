using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace LiteMonitor.src.Plugins
{
    /// <summary>
    /// 插件运行日志。
    /// 日志按天写入 logs/plugin-yyyy-MM-dd.log，只保留最近 2 天（今天和昨天）。
    /// </summary>
    public static class PluginLogger
    {
        private const int RetentionDays = 2;
        private const string FilePrefix = "plugin-";
        private const string FileExtension = ".log";

        private static readonly object _writeLock = new object();
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);
        private static DateTime _lastCleanupDate = DateTime.MinValue;

        public static string LogDirectory => Path.Combine(AppContext.BaseDirectory, "logs");

        public static string CurrentLogPath => GetLogPath(DateTime.Now);

        private static string GetLogPath(DateTime date)
        {
            return Path.Combine(LogDirectory, $"{FilePrefix}{date:yyyy-MM-dd}{FileExtension}");
        }

        public static string GetSource(PluginInstanceConfig? inst)
        {
            if (inst == null) return "Plugin";
            if (string.IsNullOrEmpty(inst.TemplateId)) return inst.Id;
            return $"{inst.TemplateId}/{inst.Id}";
        }

        public static void Info(string source, string message)
        {
            Write("INFO", source, message, null);
        }

        public static void Warn(string source, string message)
        {
            Write("WARN", source, message, null);
        }

        public static void Error(string source, string message, Exception? ex = null)
        {
            Write("ERROR", source, message, ex);
        }

        public static void Info(PluginInstanceConfig? inst, string message)
        {
            Write("INFO", GetSource(inst), message, null);
        }

        public static void Warn(PluginInstanceConfig? inst, string message)
        {
            Write("WARN", GetSource(inst), message, null);
        }

        public static void Error(PluginInstanceConfig? inst, string message, Exception? ex = null)
        {
            Write("ERROR", GetSource(inst), message, ex);
        }

        private static void Write(string level, string source, string message, Exception? ex)
        {
            DateTime now = DateTime.Now;

            var sb = new StringBuilder();
            sb.Append('[')
              .Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
              .Append("] [")
              .Append(level)
              .Append("] [")
              .Append(string.IsNullOrWhiteSpace(source) ? "Plugin" : source)
              .Append("] ")
              .Append(Flatten(message));

            if (ex != null)
            {
                sb.Append(" | ").Append(DescribeException(ex));
            }

            string line = sb.ToString();
            Debug.WriteLine("[PluginLogger] " + line);

            lock (_writeLock)
            {
                try
                {
                    Directory.CreateDirectory(LogDirectory);
                    CleanupOldLogsCore(now.Date);
                    File.AppendAllText(GetLogPath(now), line + Environment.NewLine, Utf8NoBom);
                }
                catch (Exception writeEx)
                {
                    Debug.WriteLine("[PluginLogger] 写入插件日志失败: " + writeEx.Message);
                }
            }
        }

        /// <summary>
        /// 清理超过保留期的插件日志文件。
        /// </summary>
        public static void CleanupOldLogs()
        {
            lock (_writeLock)
            {
                _lastCleanupDate = DateTime.MinValue;
                CleanupOldLogsCore(DateTime.Now.Date);
            }
        }

        private static void CleanupOldLogsCore(DateTime today)
        {
            if (_lastCleanupDate == today) return;

            try
            {
                _lastCleanupDate = today;
                if (!Directory.Exists(LogDirectory)) return;

                // 保留今天和昨天，删除更早的日志。
                DateTime oldestKeep = today.AddDays(-(RetentionDays - 1));

                foreach (string file in Directory.EnumerateFiles(LogDirectory, FilePrefix + "*" + FileExtension))
                {
                    try
                    {
                        string name = Path.GetFileName(file);
                        string datePart = name.Substring(FilePrefix.Length, name.Length - FilePrefix.Length - FileExtension.Length);

                        if (DateTime.TryParseExact(datePart, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                                DateTimeStyles.None, out DateTime fileDate))
                        {
                            if (fileDate < oldestKeep) File.Delete(file);
                        }
                        else if (File.GetLastWriteTime(file) < oldestKeep)
                        {
                            File.Delete(file);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        /// <summary>
        /// 记录 URL 时隐藏查询参数值，避免 API Key / Token 等写入日志。
        /// </summary>
        public static string SanitizeUrl(string? rawUrl)
        {
            if (string.IsNullOrWhiteSpace(rawUrl)) return "";

            if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out Uri? uri))
            {
                int q = rawUrl.IndexOf('?');
                return q >= 0 ? rawUrl.Substring(0, q) + "?***" : rawUrl;
            }

            string query = uri.Query;
            if (string.IsNullOrEmpty(query))
            {
                return $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}";
            }

            var parts = query.TrimStart('?')
                             .Split('&', StringSplitOptions.RemoveEmptyEntries)
                             .Select(part =>
                             {
                                 int eq = part.IndexOf('=');
                                 return eq >= 0 ? part.Substring(0, eq) + "=***" : part;
                             });

            return $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}?{string.Join("&", parts)}";
        }

        /// <summary>
        /// 打开当前日志文件；如果今天还没有日志，则打开日志目录供查看历史文件。
        /// </summary>
        public static void OpenLogFile()
        {
            try
            {
                string? target = null;
                if (Directory.Exists(LogDirectory))
                {
                    target = Directory.GetFiles(LogDirectory, FilePrefix + "*" + FileExtension)
                        .OrderByDescending(File.GetLastWriteTimeUtc)
                        .FirstOrDefault();
                }

                if (target != null && File.Exists(target))
                {
                    Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
                    return;
                }

                Directory.CreateDirectory(LogDirectory);
                Process.Start(new ProcessStartInfo(LogDirectory) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[PluginLogger] 打开插件日志失败: " + ex.Message);
            }
        }

        private static string Flatten(string? text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();
        }

        private static string DescribeException(Exception ex)
        {
            var sb = new StringBuilder();
            Exception? current = ex;
            int depth = 0;

            while (current != null && depth < 4)
            {
                if (depth > 0) sb.Append(" -> ");
                sb.Append(current.GetType().Name).Append(": ").Append(current.Message);
                current = current.InnerException;
                depth++;
            }

            return Flatten(sb.ToString());
        }
    }
}
