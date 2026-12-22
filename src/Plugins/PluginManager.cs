using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using LiteMonitor;
using LiteMonitor.src.Core;
using LiteMonitor.src.WebServer;
using LiteMonitor.src.SystemServices.InfoService;

namespace LiteMonitor.src.Plugins
{
    /// <summary>
    /// 插件管理器 (Refactored)
    /// 负责插件的加载、生命周期管理以及调度执行
    /// </summary>
    public class PluginManager
    {
        private static PluginManager _instance;
        public static PluginManager Instance => _instance ??= new PluginManager();

        private readonly List<PluginTemplate> _templates = new();
        private readonly Dictionary<string, System.Timers.Timer> _timers = new();
        private readonly Dictionary<string, System.Threading.CancellationTokenSource> _cts = new();
        private readonly ConcurrentDictionary<string, int> _consecutiveFailures = new();
        private readonly Dictionary<string, string> _configSnapshots = new();
        private readonly PluginExecutor _executor;

        public event Action OnPluginSchemaChanged;

        private PluginManager()
        {
            _executor = new PluginExecutor();
            _executor.OnSchemaChanged += () => OnPluginSchemaChanged?.Invoke();
        }

        public void LoadPlugins(string directoryPath)
        {
            if (!Directory.Exists(directoryPath))
            {
                PluginLogger.Warn("PluginManager", $"插件目录不存在: {directoryPath}");
                try { Directory.CreateDirectory(directoryPath); } catch { }
                return;
            }

            PluginLogger.Info("PluginManager", $"加载插件目录: {directoryPath}");

            // 1. 加载模版
            _templates.Clear();
            var files = Directory.GetFiles(directoryPath, PluginConstants.CONFIG_EXT);
            foreach (var file in files)
            {
                try
                {
                    var json = File.ReadAllText(file);
                    var tmpl = JsonSerializer.Deserialize<PluginTemplate>(json);
                    if (tmpl != null && !string.IsNullOrEmpty(tmpl.Id))
                    {
                        _templates.Add(tmpl);
                    }
                    else
                    {
                        PluginLogger.Warn("PluginManager", $"忽略缺少 id 的插件文件: {Path.GetFileName(file)}");
                    }
                }
                catch (Exception ex)
                {
                    PluginLogger.Error("PluginManager", $"加载插件文件失败: {Path.GetFileName(file)}", ex);
                }
            }

            PluginLogger.Info("PluginManager", $"插件模板加载完成: {_templates.Count}/{files.Length} 个 [{string.Join(", ", _templates.Select(t => t.Id))}]");

            // 2. 自动同步逻辑 (确保新插件出现在配置中，且已删除的插件被清理)
            var settings = Settings.Load();
            bool changed = false;

            // [新增] 清理失效的插件实例 (Template 不存在的)
            var instancesToRemove = new List<PluginInstanceConfig>();
            foreach (var inst in settings.PluginInstances)
            {
                if (!_templates.Any(t => t.Id == inst.TemplateId))
                {
                    instancesToRemove.Add(inst);
                }
            }

            foreach (var inst in instancesToRemove)
            {
                settings.PluginInstances.Remove(inst);
                // 同时清理关联的 MonitorItems
                PluginMonitorSyncService.Instance.RemoveMonitorItems(inst.Id, saveIfChanged: false);
                PluginLogger.Info("PluginManager", $"清理已失效的插件实例: {inst.TemplateId}/{inst.Id}");
                changed = true;
            }

            // [原有] 添加新插件实例
            foreach (var tmpl in _templates)
            {
                if (!settings.PluginInstances.Any(x => x.TemplateId == tmpl.Id))
                {
                    string newId = tmpl.Id;
                    if (settings.PluginInstances.Any(x => x.Id == newId))
                    {
                         newId = Guid.NewGuid().ToString("N").Substring(0, 8);
                    }

                    var newInst = new PluginInstanceConfig
                    {
                        Id = newId,
                        TemplateId = tmpl.Id,
                        Enabled = false
                    };
                    
                    if (tmpl.Inputs != null)
                    {
                        foreach(var input in tmpl.Inputs)
                        {
                            newInst.InputValues[input.Key] = input.DefaultValue;
                        }
                    }
                    
                    settings.PluginInstances.Add(newInst);
                    PluginLogger.Info("PluginManager", $"为新插件模板创建实例: {tmpl.Id} (默认禁用)");
                    changed = true;
                }
            }
            if (changed) settings.Save();
        }

        public List<PluginTemplate> GetAllTemplates()
        {
            return _templates;
        }

        private void CleanupPluginData(string instanceId)
        {
            if (string.IsNullOrEmpty(instanceId)) return;
            
            // 1. Remove raw values injected by plugin (Key starts with instanceId)
            InfoService.Instance.RemoveDataByPrefix(instanceId);
            
            // 2. Remove dynamic properties (Label, ShortLabel, etc.)
            // Keys are like PROP.Label.DASH.{instanceId}.{OutputKey}
            InfoService.Instance.RemoveDataByPrefix("PROP.Label.DASH." + instanceId);
            InfoService.Instance.RemoveDataByPrefix("PROP.ShortLabel.DASH." + instanceId);
            InfoService.Instance.RemoveDataByPrefix("PROP.Unit.DASH." + instanceId); // If we add Unit support later
        }

        public void Reload(Settings cfg)
        {
            // 1. Identify active instances
            var currentIds = _timers.Keys.ToList();
            var newInstances = cfg.PluginInstances.Where(x => x.Enabled).ToDictionary(x => x.Id);

            // 2. Process Removals
            foreach (var id in currentIds)
            {
                if (!newInstances.ContainsKey(id))
                {
                    StopInstance(id);
                    _configSnapshots.Remove(id);
                    CleanupPluginData(id);
                    PluginLogger.Info("PluginManager", $"插件已停用或移除，停止实例并清理数据: {id}");
                }
            }

            // 3. Process Additions & Updates
            foreach (var kv in newInstances)
            {
                var inst = kv.Value;
                string newHash = GetConfigHash(inst);
                bool needsRestart = false;

                if (_timers.ContainsKey(inst.Id))
                {
                    // Exists. Check if changed.
                    if (_configSnapshots.TryGetValue(inst.Id, out var oldHash) && oldHash == newHash)
                    {
                        continue; // Stable, skip
                    }
                    needsRestart = true;
                    StopInstance(inst.Id);
                }
                else
                {
                    needsRestart = true;
                }

                if (needsRestart)
                {
                    var tmpl = _templates.FirstOrDefault(x => x.Id == inst.TemplateId);
                    if (tmpl != null)
                    {

                        PluginMonitorSyncService.Instance.SyncMonitorItem(inst, tmpl, saveIfChanged: false);
                        PluginLogger.Info(inst, "插件配置已变更，重新启动实例");
                        StartInstance(inst, tmpl);
                        _configSnapshots[inst.Id] = newHash;
                    }
                }
            }
            
            // Force save once if needed, or rely on caller? 
            // Caller (SettingsForm) already saves. But SyncMonitorItem might have added new items to Settings.
            // Let's save just in case structure changed.
            Settings.Load().Save();
        }
        
        private string GetConfigHash(PluginInstanceConfig inst)
        {
            try { return JsonSerializer.Serialize(inst); } catch { return ""; }
        }

        private void StopInstance(string instanceId)
        {
            bool hadTimer = false;
            if (_timers.TryGetValue(instanceId, out var timer))
            {
                timer.Stop();
                timer.Dispose();
                _timers.Remove(instanceId);
                hadTimer = true;
            }

            if (_cts.TryGetValue(instanceId, out var cts))
            {
                cts.Cancel();
                cts.Dispose();
                _cts.Remove(instanceId);
            }

            if (hadTimer)
            {
                PluginLogger.Info("PluginManager", $"停止插件实例: {instanceId}");
            }

            // Reset failure count
            _consecutiveFailures.TryRemove(instanceId, out _);
        }

        public void Start()
        {
            Stop();
            _configSnapshots.Clear();

            var settings = Settings.Load();
            bool anyChange = false;
            int startedCount = 0;

            foreach (var inst in settings.PluginInstances)
            {
                if (!inst.Enabled) continue;

                var tmpl = _templates.FirstOrDefault(x => x.Id == inst.TemplateId);
                if (tmpl == null) continue;

                bool changed = PluginMonitorSyncService.Instance.SyncMonitorItem(inst, tmpl, saveIfChanged: false);
                if (changed) anyChange = true;

                StartInstance(inst, tmpl);
                startedCount++;
                _configSnapshots[inst.Id] = GetConfigHash(inst);
            }

            PluginLogger.Info("PluginManager", $"插件调度已启动，共启动 {startedCount} 个启用实例");
            if (anyChange) settings.Save();
        }
        
        public void RestartInstance(string instanceId, PluginInstanceConfig configOverride = null)
        {
            StopInstance(instanceId);
            
            PluginInstanceConfig inst;
            if (configOverride != null)
            {
                inst = configOverride;
            }
            else
            {
                var settings = Settings.Load();
                inst = settings.PluginInstances.FirstOrDefault(x => x.Id == instanceId);
            }
            
            if (inst == null || !inst.Enabled)
            {
                // Clean up items if disabled
                PluginMonitorSyncService.Instance.RemoveMonitorItems(instanceId, saveIfChanged: true);
                PluginLogger.Info("PluginManager", $"插件处于禁用状态，停止运行: {instanceId}");
                return;
            }

            var tmpl = _templates.FirstOrDefault(x => x.Id == inst.TemplateId);
            if (tmpl == null) return;

            PluginMonitorSyncService.Instance.SyncMonitorItem(inst, tmpl, saveIfChanged: true);
            StartInstance(inst, tmpl);
            _configSnapshots[inst.Id] = GetConfigHash(inst);
        }

        public void RemoveInstance(string instanceId)
        {
            StopInstance(instanceId);
            _configSnapshots.Remove(instanceId);
            CleanupPluginData(instanceId);

            PluginMonitorSyncService.Instance.RemoveMonitorItems(instanceId, saveIfChanged: true);
            PluginLogger.Info("PluginManager", $"删除插件实例: {instanceId}");
        }

        public void Stop()
        {
            foreach (var t in _timers.Values)
            {
                t.Stop();
                t.Dispose();
            }
            _timers.Clear();

            foreach (var cts in _cts.Values)
            {
                cts.Cancel();
                cts.Dispose();
            }
            _cts.Clear();
        }

        private bool IsPluginVisible(string instanceId)
        {
            var settings = Settings.Load();
            if (settings?.MonitorItems == null) return false;

            // 1. Web Server Check
            if (LiteWebServer.Instance != null && LiteWebServer.Instance.IsRunning) return true;

            // 2. Monitor Items Visibility Check
            string prefix = PluginConstants.DASH_PREFIX + instanceId + ".";
            lock (settings.MonitorItems)
            {
                foreach (var item in settings.MonitorItems)
                {
                    if (item.Key.StartsWith(prefix))
                    {
                        if (item.VisibleInPanel || item.VisibleInTaskbar) return true;
                    }
                }
            }
            return false;
        }

        public static int GetMinimumInterval(PluginTemplate tmpl)
        {
            return Math.Max(PluginConstants.DEFAULT_INTERVAL, tmpl?.Execution?.MinInterval ?? 0);
        }

        public static int GetEffectiveInterval(PluginInstanceConfig inst, PluginTemplate tmpl)
        {
            int interval = inst.CustomInterval > 0 ? inst.CustomInterval : tmpl.Execution.Interval;
            return Math.Max(interval, GetMinimumInterval(tmpl));
        }

        private void StartInstance(PluginInstanceConfig inst, PluginTemplate tmpl)
        {
            var cts = new System.Threading.CancellationTokenSource();
            _cts[inst.Id] = cts;

            // 设定间隔 (单位：秒)
            int interval = GetEffectiveInterval(inst, tmpl);

            // 使用 Timer 统一调度：初始间隔设为极短(例如 50ms)以触发立即执行
            // 这样第一次执行的结果也能被捕获，从而触发失败重试逻辑
            var newTimer = new System.Timers.Timer(50); 
            newTimer.AutoReset = false; // Stop-Wait 模式
            
            newTimer.Elapsed += async (s, e) =>
            {
                if (cts.IsCancellationRequested) return;

                // [Optimization] On-Demand Update: Skip if not visible
                if (!IsPluginVisible(inst.Id))
                {
                    newTimer.Interval = 2000; // Check again in 2s
                    return;
                }

                try
                {
                    // Execute and get success status
                    bool success = await _executor.ExecuteInstanceAsync(inst, tmpl, cts.Token);

                    // 动态调整间隔：如果失败，使用快速重试间隔 (5s)；如果成功，恢复正常间隔
                    if (!success)
                    {
                        // 失败逻辑：线性退避 (5s, 10s, 15s... max 60s)
                        int fails = _consecutiveFailures.AddOrUpdate(inst.Id, 1, (k, v) => v + 1);
                        int backoff = Math.Min(fails * PluginConstants.RETRY_INTERVAL_MS, 60000);

                        // [Fix] 连续失败达到一定次数时，尝试重置网络客户端，以应对网络环境切换(如VPN/代理)导致的连接僵死
                        // [Optimization] Reduced threshold from 5 to 3 to recover faster from network changes
                        if (fails >= 3 && fails % 3 == 0)
                        {
                            PluginLogger.Warn(inst, $"连续失败 {fails} 次，重置网络客户端并清理缓存");
                            _executor.ResetNetworkClients();
                            _executor.ClearCache(inst.Id);
                        }

                        newTimer.Interval = backoff;
                        PluginLogger.Warn(inst, $"第 {fails} 次连续失败，{backoff} ms 后重试");
                    }
                    else
                    {
                        // 成功：重置失败计数
                        if (_consecutiveFailures.TryRemove(inst.Id, out int previousFails))
                        {
                            PluginLogger.Info(inst, $"执行已恢复正常（此前连续失败 {previousFails} 次）");
                        }
                        newTimer.Interval = interval * 1000;
                    }
                }
                catch (Exception ex)
                {
                    PluginLogger.Error(inst, "定时执行异常", ex);

                    // 异常逻辑：同样应用退避
                    int fails = _consecutiveFailures.AddOrUpdate(inst.Id, 1, (k, v) => v + 1);
                    int backoff = Math.Min(fails * PluginConstants.RETRY_INTERVAL_MS, 60000);// 最大 60s
                    newTimer.Interval = backoff;
                }
                finally 
                {
                    if (_timers.ContainsKey(inst.Id) && inst.Enabled && !cts.IsCancellationRequested)
                    {
                        try { newTimer.Start(); } catch {} 
                    }
                }
            };
            
            newTimer.Start();
            _timers[inst.Id] = newTimer;

            int targetCount = (inst.Targets != null && inst.Targets.Count > 0) ? inst.Targets.Count : 1;
            PluginLogger.Info(inst, $"插件已启动 (模板: {tmpl.Id}, 刷新间隔: {interval}s, 目标数: {targetCount})");

            // ★★★ Inject Initial Loading State ★★★
            InitDefaultValues(inst, tmpl);
        }

        private void InitDefaultValues(PluginInstanceConfig inst, PluginTemplate tmpl)
        {
            if (tmpl.Outputs == null) return;
            
            // Logic must match PluginExecutor to generate correct keys
            int targetCount = (inst.Targets != null && inst.Targets.Count > 0) ? inst.Targets.Count : 1;
            bool hasTargets = (inst.Targets != null && inst.Targets.Count > 0);

            for (int i = 0; i < targetCount; i++)
            {
                string keySuffix = hasTargets ? $".{i}" : "";
                
                foreach (var output in tmpl.Outputs)
                {
                    string injectKey = inst.Id + keySuffix + "." + output.Key;
                    
                    // Only inject if currently empty to avoid flashing "..." on reload if data exists
                    if (string.IsNullOrEmpty(InfoService.Instance.GetValue(injectKey)))
                    {
                        InfoService.Instance.InjectValue(injectKey, PluginConstants.STATUS_LOADING);
                    }
                }
            }
        }

        // 委托给 Service 的 UI 辅助方法
        public string TryGetSmartLabel(string itemKey, string targetField = "label")
        {
            return PluginMonitorSyncService.Instance.TryGetSmartLabel(itemKey, _templates, targetField);
        }
    }
}
