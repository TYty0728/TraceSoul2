using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using TraceSoul2.Data;
using TraceSoul2.Logic;
using TraceSoul2.Manager;
using TraceSoul2.Plugins;
using TraceSoul2.Plugins.Builtin;
using TraceSoul2.Tools.Memory;
using TraceSoul2.Util;

namespace TraceSoul2.Host
{
    /// <summary>C# 常驻宿主：Moment → Brain → Reply。Unity 不在这条链上。</summary>
    public sealed class SoulRuntime : IDisposable
    {
        public const string DefaultConversationId = "tracesoul2";

        public async Task<IdentityReorganizationLogic.Draft> ApplyIdentityReorganizationAsync(string slot, string id, CancellationToken token)
        {
            await gate.WaitAsync(token);
            try
            {
                using var maintenanceStore = new SqliteMemoryManager(Path.Combine(DataDirectory, "tracesoul2-brainframe.sqlite3"));
                var result = IdentityReorganizationLogic.Apply(maintenanceStore, ConversationId, slot, id);
                RebuildOntology();
                Emit("身份重整已写回同一主体：" + slot + "。关联日构建可继续收尾。");
                return result;
            }
            finally { gate.Release(); }
        }

        private readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);

        public async Task<bool> RetractLastUtteranceAsync(string expectedId, CancellationToken token)
        {
            await gate.WaitAsync(token);
            try
            {
                if (!Store.RetractLatestPrivateUtterance(ConversationId, expectedId)) return false;
                LastTurn = null;
                RebuildOntology();
                Emit("GM 已撤回最近一条私密发言。");
                return true;
            }
            finally { gate.Release(); }
        }
        private readonly Channel<KernelLogic.DeferredTurnWork> deferredTurns =
            Channel.CreateUnbounded<KernelLogic.DeferredTurnWork>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });
        private readonly CancellationTokenSource deferredCts = new CancellationTokenSource();
        private readonly Task deferredWorker;
        private readonly Channel<KernelLogic.DeferredTurnWork> maintenanceTurns =
            Channel.CreateUnbounded<KernelLogic.DeferredTurnWork>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        private readonly Task maintenanceWorker;
        // 连续聊天只保留最新快照；正在执行的一份由提交版本检查防止倒写。
        private readonly Channel<KernelLogic.DeferredTurnWork> stateMaintenanceTurns =
            Channel.CreateBounded<KernelLogic.DeferredTurnWork>(new BoundedChannelOptions(1) {
                SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.DropOldest });
        private readonly Task stateMaintenanceWorker;
        private readonly RecentEventLog eventLog = new RecentEventLog();
        private readonly Queue<PluginEventData> pendingBackground = new Queue<PluginEventData>();
        private readonly SqliteVectorManager vectorStore;
        private readonly SoulRuntimeSettings runtimeSettings;
        private HierarchicalVectorRouterLogic router;
        private MemoryRecallEngine recallEngine;
        private OnnxBgeEncoder encoder;
        private string nerveProviderId;
        private bool disposed;

        public string ConversationId { get { return DefaultConversationId; } }
        // Process-only control for local hardware sessions; persistent schedules and role settings stay intact.
        public bool AutomaticWorkPaused { get; } = string.Equals(
            Environment.GetEnvironmentVariable("TRACESOUL2_PAUSE_AUTOMATIC_WORK"), "1", StringComparison.Ordinal);
        public string DataDirectory { get; private set; }
        public string PluginsDirectory { get; private set; }
        public string PluginsDataDirectory { get; private set; }
        public SqliteMemoryManager Store { get; private set; }
        public TracePluginManager Plugins { get; private set; }
        public LlmProviderStore Providers { get; private set; }
        public WxxzPlatform Wxxz { get; private set; }
        public WxxzVoiceMonitor WxxzMonitor { get; private set; }
        public WxxzDeviceControl WxxzDevice { get; private set; }
        private Task deviceManualTask=Task.CompletedTask;
        private CancellationTokenSource deviceManualCancel;
        public int HistoryWindowMax { get; private set; }
        public int HistoryWindowAlign { get; private set; }
        public int HistoryWindowMin { get; private set; }
        public int HeartbeatMinMinutes { get; private set; }
        public int HeartbeatMaxMinutes { get; private set; }
        public ChatTurnResultData LastTurn { get; private set; }
        public MemoryNerveSettings NerveSettings { get; private set; }

        public SoulRuntime(
            string dataDirectory,
            string pluginsDirectory = null,
            string pluginsDataDirectory = null)
        {
            DataDirectory = dataDirectory ?? throw new ArgumentNullException("dataDirectory");
            Directory.CreateDirectory(DataDirectory);
            runtimeSettings = SoulRuntimeSettings.Load(Path.Combine(DataDirectory, "runtime-settings.json"));
            HistoryWindowMax = runtimeSettings.HistoryWindowMax;
            HistoryWindowAlign = runtimeSettings.HistoryWindowAlign;
            HistoryWindowMin = runtimeSettings.ContextInjectionCount;
            HeartbeatMinMinutes = runtimeSettings.HeartbeatMinMinutes;
            HeartbeatMaxMinutes = runtimeSettings.HeartbeatMaxMinutes;
            Store = new SqliteMemoryManager(Path.Combine(DataDirectory, "tracesoul2-brainframe.sqlite3"));
            vectorStore = new SqliteVectorManager(Path.Combine(DataDirectory, "tracesoul2-vectors.sqlite3"));
            router = new HierarchicalVectorRouterLogic(new BagOfCharsVectorEncoder(), vectorStore);
            var services = new TracePluginServices(Store, router);
            services.DataDirectory = DataDirectory;
            services.LifeState = new JsonLifeStateStore(DataDirectory, Store.WasUtteranceTurnRetracted);
            services.HeartbeatMinMinutes = HeartbeatMinMinutes;
            services.HeartbeatMaxMinutes = HeartbeatMaxMinutes;
            services.TimingLog = Emit;
            liveServices = services;
            Providers = new LlmProviderStore(Path.Combine(DataDirectory, "llm-providers.json"));
            services.Providers = Providers;
            services.ReviewLlm = Providers.CreateReviewClient();
            services.ContextPack = new LlmContextAssembler();
            Plugins = new TracePluginManager(Store, services);
            Plugins.Discover(typeof(DialogueTracePlugin).Assembly);
            IdentityCardLogic.PreferDataDirectory(DataDirectory);
            // 外部插件包：家目录 plugins/，可被 TRACESOUL2_PLUGINS 覆盖。不再写死盘符。
            var pluginsDir = string.IsNullOrWhiteSpace(pluginsDirectory)
                ? Environment.GetEnvironmentVariable("TRACESOUL2_PLUGINS")
                : pluginsDirectory;
            if (string.IsNullOrWhiteSpace(pluginsDir) && TraceHome.Current != null)
                pluginsDir = TraceHome.Current.PluginsDirectory;
            if (string.IsNullOrWhiteSpace(pluginsDir))
                pluginsDir = Path.Combine(TraceHome.DefaultRoot(), "plugins");
            PluginsDirectory = Path.GetFullPath(pluginsDir);
            if (string.IsNullOrWhiteSpace(pluginsDataDirectory))
                pluginsDataDirectory = Environment.GetEnvironmentVariable(TraceHome.EnvPluginsData);
            if (string.IsNullOrWhiteSpace(pluginsDataDirectory) && TraceHome.Current != null)
                pluginsDataDirectory = TraceHome.Current.PluginsDataDirectory;
            if (string.IsNullOrWhiteSpace(pluginsDataDirectory))
                pluginsDataDirectory = Path.Combine(
                    Path.GetDirectoryName(PluginsDirectory) ?? PluginsDirectory,
                    "plugins_data");
            PluginsDataDirectory = Path.GetFullPath(pluginsDataDirectory);
            try { services.Expressions = CreateExpressionLibrary(); }
            catch { Emit("共享表情库未载入，请检查情绪词表和图片索引；不影响普通对话。"); }
            Directory.CreateDirectory(PluginsDirectory);
            Directory.CreateDirectory(PluginsDataDirectory);
            try { Providers.ImportLocalVoice(Path.Combine(PluginsDataDirectory, "local-voice", "config.json")); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException)
            { Emit("本地千问供应商未自动迁移，请在大脑 · LLM中配置；原凭据文件保留。"); }
            Wxxz = new WxxzPlatform(voiceprintPath: Path.Combine(DataDirectory, "wxxz", "owner-voiceprint.json"),
                speech: new WxxzSpeech(Path.Combine(DataDirectory, "wxxz", "speech.json"),
                    Path.Combine(PluginsDataDirectory, "qq-tts", "config.json"),
                    localConfigPath: Path.Combine(PluginsDataDirectory,"local-voice","config.json"),
                    localProvider: () => Providers.SpeechProvider()));
            Plugins.RegisterExternal(Wxxz);
            WxxzMonitor=new WxxzVoiceMonitor(StartManagedWxxzCallAsync,ListenManagedWxxzAsync,ReplyManagedWxxzAsync,
                async id=>{await Wxxz.StopCallAsync(id,CancellationToken.None);},
                (phase,code,reason)=>Wxxz.Diagnostics.Add(phase,code,reason));
            Wxxz.MonitorStatus=()=>WxxzMonitor.Status();
            Wxxz.ManagedAdmissionAllowed=call=>WxxzMonitor.AdmissionAllowed(call);
            WxxzDevice=new WxxzDeviceControl(Wxxz.ExchangeDeviceControlAsync,DeviceWxxzActionAsync,()=>
            {
                var monitor=WxxzMonitor.Status();
                var manualBusy=!deviceManualTask.IsCompleted;
                var phase=Wxxz.ManualRecording?(manualBusy?"thinking":"listening"):
                    manualBusy&&Wxxz.DisplayState().state!="speaking"?"thinking":Wxxz.DisplayState().state;
                return(Wxxz.ManualRecording||manualBusy||(monitor.active?monitor.state=="running":Wxxz.HasCall),phase,
                    Plugins.GetPlugins().Any(x=>x.Id==WxxzPlatform.Id&&x.Enabled));
            });
            Wxxz.DeviceControlStatus=()=>WxxzDevice.Status();
            externalPlugins = new ExternalPluginLoader(PluginsDirectory, PluginsDataDirectory);
            externalPlugins.ScanAndLoad(Plugins, Emit);
            // 记忆神经已改造成新事件结构（event_indexes/event_entries），只读召回，强制启用
            // （历史版本曾因引用已删除的旧表而把它持久化为禁用）。构筑与浸染仍由每日管线完成。
            Plugins.SetEnabled("builtin.memory", true);
            NerveSettings = MemoryNerveSettings.Load(Path.Combine(DataDirectory, "memory-nerve.json"));
            TryWireMemoryEngine(services);
            RebuildOntology();
            if (!AutomaticWorkPaused)
            {
                QueueStartupOverview();
                QueueStartupReading();
            }
            else Emit("本次进程暂停自动日构建、后台活动和启动整理，手动对话与开发板仍可使用。");
            deferredWorker = Task.Run(() => RunDeferredTurnLoopAsync(deferredTurns.Reader, deferredCts.Token));
            maintenanceWorker = Task.Run(() => RunDeferredTurnLoopAsync(maintenanceTurns.Reader, deferredCts.Token));
            stateMaintenanceWorker = Task.Run(() => RunDeferredTurnLoopAsync(stateMaintenanceTurns.Reader, deferredCts.Token));
            Emit("宿主已启动");
        }

        private IExpressionLibrary CreateExpressionLibrary()=>new ExpressionLibrary(Path.Combine(AppContext.BaseDirectory,"emotion_tags.json"),
            Path.Combine(PluginsDataDirectory,"qq-sticker"),Path.Combine(PluginsDirectory,"qq-sticker"),()=>liveServices.Embedding);
        public IExpressionLibrary Expressions => liveServices.Expressions??throw new InvalidOperationException("共享表情库尚未就绪，请检查词表和索引。");
        public object ReloadExpressions()
        {
            var replacement=CreateExpressionLibrary(); // Preserve the old library if validation fails.
            liveServices.Expressions=replacement;return replacement.Catalog();
        }
        public object SaveExpressionSemantics(string id,string[] tags)
        {
            var replacement=((ExpressionLibrary)Expressions).WithSemanticTags(id,tags);
            liveServices.Expressions=replacement;return replacement.Catalog();
        }
        public object SaveExpressionEnabled(string id,bool enabled)
        {
            var replacement=((ExpressionLibrary)Expressions).WithEnabled(id,enabled);
            liveServices.Expressions=replacement;return replacement.Catalog();
        }
        public object SetHistoryWindow(int max, int align)
        {
            if (align <= 0)
                align = HistoryWindowAlign > 0
                    ? HistoryWindowAlign
                    : CommonContextPackLogic.HistoryWindowAlign;
            var window = CommonContextPackLogic.NormalizeHistoryWindow(max, align);
            HistoryWindowMax = window.Max;
            HistoryWindowAlign = window.Align;
            HistoryWindowMin = window.Min;
            runtimeSettings.HistoryWindowMax = window.Max;
            runtimeSettings.HistoryWindowAlign = window.Align;
            runtimeSettings.ContextInjectionCount = window.Min;
            runtimeSettings.Save(Path.Combine(DataDirectory, "runtime-settings.json"));
            Emit(window.Max == 0
                ? "上下文拼接已关闭"
                : "上下文拼接已更新：最高 " + window.Max + " 条，滑动 " + window.Align +
                  " 条（窗口 " + window.Min + "～" + window.Max + "）");
            return new
            {
                max = window.Max,
                align = window.Align,
                min = window.Min,
                limit = window.Max
            };
        }

        public object SetHeartbeatRange(int minMinutes, int maxMinutes)
        {
            HeartbeatLogic.NormalizeRange(ref minMinutes, ref maxMinutes);
            HeartbeatMinMinutes = minMinutes;
            HeartbeatMaxMinutes = maxMinutes;
            runtimeSettings.HeartbeatMinMinutes = minMinutes;
            runtimeSettings.HeartbeatMaxMinutes = maxMinutes;
            runtimeSettings.HeartbeatRangeSpecified = true;
            runtimeSettings.Save(Path.Combine(DataDirectory, "runtime-settings.json"));
            if (liveServices != null)
            {
                liveServices.HeartbeatMinMinutes = minMinutes;
                liveServices.HeartbeatMaxMinutes = maxMinutes;
            }
            Emit(HeartbeatLogic.IsEnabled(minMinutes, maxMinutes)
                ? "心跳范围已更新：" + minMinutes + "–" + maxMinutes + " 分钟"
                : "心跳已关闭");
            return new { minMinutes, maxMinutes };
        }

        /// <summary>注入记忆神经的子代理小模型与 BGE 语义向量引擎；失败则退回字符路由。</summary>
        private void TryWireMemoryEngine(TracePluginServices services)
        {
            try
            {
                var modelDir = Path.Combine(AppContext.BaseDirectory, "Models", "BgeSmallZh");
                encoder = new OnnxBgeEncoder(
                    Path.Combine(modelDir, "bge-small-zh-v1.5.onnx"),
                    Path.Combine(modelDir, "vocab.txt"));
                recallEngine = new MemoryRecallEngine(encoder, vectorStore)
                {
                    DefaultTopK = Math.Max(1, Math.Min(10, NerveSettings.TopK))
                };
                router = new HierarchicalVectorRouterLogic(encoder, vectorStore);
                services.SetRouter(router);
                services.Recall = recallEngine;
                services.Embedding = new BgeEmbeddingService(encoder);
                services.NerveLlm = BuildNerveClient();
                servicesNerveReady = services.NerveLlm != null;
                Emit("记忆神经：子代理小模型 + BGE 语义向量已就绪（标签路由与拼装共用，top_k=" + recallEngine.DefaultTopK + "）");
            }
            catch (Exception exception)
            {
                Emit("记忆神经引擎未就绪（退回字符路由）：" + exception.Message);
            }
        }

        /// <summary>
        /// 子代理小模型：优先用设置里指定的提供商槽（provider_id），否则用当前提供商
        /// 并压低温（0.1）与关闭思考。找不到可用 Key 时返回 null（插件走字符路由兜底）。
        /// </summary>
        private ILlmClient BuildNerveClient()
        {
            var wanted = string.IsNullOrWhiteSpace(NerveSettings.ProviderId)
                ? Providers.CurrentId
                : NerveSettings.ProviderId;
            var record = Providers.Get(wanted) ?? Providers.Get(Providers.CurrentId);
            if (record == null || string.IsNullOrWhiteSpace(record.apiKey)) return null;
            nerveProviderId = record.id;
            var config = new DeepSeekConfigData
            {
                ProviderId = record.id,
                ApiKey = record.apiKey,
                BaseUrl = record.baseUrl,
                Model = record.model,
                Temperature = 0.1f,
                TopP = record.topP <= 0 ? 1f : record.topP,
                MaxTokens = 4096,
                TimeoutSeconds = record.timeout <= 0 ? 120 : record.timeout,
                TransientErrorRetries = record.transientRetries,
                ThinkingEnabled = false,
                ReasoningEffort = string.Empty,
                EmptyContentRetries = 1
            };
            return new ProtectedLlmClient(new DeepSeekClientManager(config), Providers.Protection);
        }

        /// <summary>记忆神经状态（控制台设置区展示）。</summary>
        public object NerveStatus()
        {
            return new
            {
                top_k = recallEngine == null ? NerveSettings.TopK : recallEngine.DefaultTopK,
                provider_id = NerveSettings.ProviderId ?? string.Empty,
                effective_provider_id = nerveProviderId ?? Providers.CurrentId,
                effective_model = Providers.Get(nerveProviderId ?? Providers.CurrentId)?.model ?? string.Empty,
                vector_model = encoder == null ? string.Empty : encoder.ModelId,
                vectors_count = vectorStore.CountEntryEmbeddings(),
                ready = recallEngine != null && servicesNerveReady
            };
        }

        private bool servicesNerveReady;
        private TracePluginServices liveServices;
        private ExternalPluginLoader externalPlugins;

        /// <summary>外部插件包状态（目录 + 各包加载/启用/错误）。</summary>
        public object ExternalPluginStatus()
        {
            return externalPlugins == null
                ? new { directory = string.Empty, dataDirectory = string.Empty, packages = new List<object>() }
                : externalPlugins.Status();
        }

        /// <summary>把插件目录读取、生命周期变更与对话/后台执行放在同一互斥边界内。</summary>
        public async Task<T> ExclusiveAsync<T>(Func<T> action, CancellationToken cancellationToken)
        {
            if (action == null) throw new ArgumentNullException("action");
            await gate.WaitAsync(cancellationToken);
            try { return action(); }
            finally { gate.Release(); }
        }

        /// <summary>重新扫描插件目录：卸载全部外部包再加载（安装/卸载插件包后调用）。</summary>
        public object RescanExternalPlugins()
        {
            externalPlugins.ScanAndLoad(Plugins, Emit);
            return ExternalPluginStatus();
        }

        /// <summary>卸载单个外部插件包，并移到扫描目录外的可恢复区。</summary>
        public object UninstallExternalPlugin(string folderOrId)
        {
            var package = externalPlugins.Find(folderOrId);
            var dataPath = package == null ? string.Empty : package.DataPath ?? string.Empty;
            var backupPath = externalPlugins.Uninstall(folderOrId, Plugins);
            if (backupPath == null) throw new KeyNotFoundException("没有外部插件包：" + folderOrId);
            Emit("外部插件已卸载：" + folderOrId +
                 (string.IsNullOrWhiteSpace(backupPath) ? string.Empty : "（可恢复于 " + backupPath + "）"));
            return new
            {
                uninstalled = true,
                id = folderOrId,
                backupPath = backupPath ?? string.Empty,
                dataPath,
                dataPreserved = !string.IsNullOrWhiteSpace(dataPath),
                status = ExternalPluginStatus()
            };
        }

        public object SetPluginEnabled(string pluginId, bool enabled)
        {
            Plugins.SetEnabled(pluginId, enabled);
            externalPlugins?.SetEnabled(pluginId, enabled);
            Emit((enabled ? "开启 " : "关闭 ") + pluginId);
            return new { id = pluginId, enabled };
        }

        public ExternalPluginPackage FindExternalPackage(string folderOrId)
        {
            return externalPlugins == null ? null : externalPlugins.Find(folderOrId);
        }

        /// <summary>控制台表单：标签 + 说明 + 当前值。密钥不写日志。</summary>
        public object ReadPluginConfig(string pluginId)
        {
            if (string.Equals(pluginId, "builtin.onebot", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(pluginId, "onebot", StringComparison.OrdinalIgnoreCase))
            {
                var form = PluginConfigStore.ReadOneBot(DataDirectory);
                return WrapConfig(pluginId, "QQ 平台（OneBot v11 / NapCat）", form);
            }
            var package = FindExternalPackage(pluginId);
            if (package == null || string.IsNullOrWhiteSpace(package.Path))
                throw new KeyNotFoundException("没有可配置的插件：" + pluginId);
            var organ = PluginConfigStore.ReadPackage(
                package.Path, package.DataPath, package.AssemblyFile);
            return WrapConfig(
                string.IsNullOrWhiteSpace(package.Id) ? pluginId : package.Id,
                string.IsNullOrWhiteSpace(package.DisplayName) ? pluginId : package.DisplayName,
                organ);
        }

        /// <summary>把器官表单写到 plugins_data，OneBot 写到角色目录。器官保存后立即重扫。</summary>
        public PluginConfigStore.SaveResult WritePluginConfig(string pluginId, Dictionary<string, JsonElement> values)
        {
            if (string.Equals(pluginId, "builtin.onebot", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(pluginId, "onebot", StringComparison.OrdinalIgnoreCase))
            {
                PluginConfigStore.WriteOneBot(DataDirectory, values);
                Emit("QQ 平台配置已保存，宿主即将重启应用…");
                return new PluginConfigStore.SaveResult
                {
                    saved = true,
                    restart = true,
                    message = "配置已保存，宿主正在重启（约 2 秒）。"
                };
            }
            var package = FindExternalPackage(pluginId);
            if (package == null || string.IsNullOrWhiteSpace(package.Path))
                throw new KeyNotFoundException("没有可配置的插件：" + pluginId);
            PluginConfigStore.WritePackage(
                package.Path, package.DataPath, package.AssemblyFile, values);
            ScanAndLoadQuiet();
            Emit("已保存并重载器官包：" + (package.Id ?? pluginId));
            return new PluginConfigStore.SaveResult
            {
                saved = true,
                restart = false,
                message = "已保存并重载。"
            };
        }

        private void ScanAndLoadQuiet()
        {
            externalPlugins.ScanAndLoad(Plugins, Emit);
        }

        private static object WrapConfig(string id, string displayName, object form)
        {
            return new { id, displayName, form };
        }

        /// <summary>更新记忆神经设置：top_k 与子代理提供商槽，立即生效并落盘。</summary>
        public object UpdateNerve(int topK, string providerId)
        {
            if (string.IsNullOrWhiteSpace(providerId)) providerId = string.Empty;
            if (!string.IsNullOrWhiteSpace(providerId) && Providers.Get(providerId) == null)
                throw new InvalidOperationException("没有这个语言模型提供商：" + providerId);
            NerveSettings.TopK = Math.Max(1, Math.Min(10, topK <= 0 ? NerveSettings.TopK : topK));
            NerveSettings.ProviderId = providerId;
            NerveSettings.Save(Path.Combine(DataDirectory, "memory-nerve.json"));
            if (recallEngine != null) recallEngine.DefaultTopK = NerveSettings.TopK;
            if (liveServices != null)
            {
                liveServices.NerveLlm = BuildNerveClient();
                servicesNerveReady = liveServices.NerveLlm != null;
            }
            Emit("记忆神经设置已更新：top_k=" + NerveSettings.TopK + "，子代理提供商=" +
                 (string.IsNullOrEmpty(NerveSettings.ProviderId) ? "当前提供商" : NerveSettings.ProviderId));
            return NerveStatus();
        }

        public void RefreshReviewClient()
        {
            if (liveServices == null) return;
            liveServices.ReviewLlm = Providers.CreateReviewClient();
        }

        public object Status()
        {
            var pair = Store.LoadPairIdentity();
            var current = Providers.Get(Providers.CurrentId);
            var home = TraceHome.Current;
            var inner = SubjectRuntimeLogic.View(Store, ConversationId, ConversationId, false);
            return new
            {
                alive = true,
                version = TraceHome.HostVersion(),
                home = home == null ? null : home.Root,
                soulId = home == null ? null : home.SoulId,
                dataDirectory = DataDirectory,
                pluginsDirectory = PluginsDirectory,
                pluginsDataDirectory = PluginsDataDirectory,
                updatesDirectory = home == null ? null : home.UpdatesDirectory,
                conversationId = ConversationId,
                username = pair.Username,
                assname = pair.Assname,
                callName = pair.CallName,
                hostTime = DateTimeOffset.Now.ToString("O"),
                automaticWorkPaused = AutomaticWorkPaused,
                llm = current == null ? null : new
                {
                    current.id,
                    current.displayName,
                    current.baseUrl,
                    current.model,
                    hasApiKey = !string.IsNullOrWhiteSpace(current.apiKey)
                },
                slots = PublicSlots(),
                contextInjectionCount = HistoryWindowMax,
                historyWindowMax = HistoryWindowMax,
                historyWindowAlign = HistoryWindowAlign,
                historyWindowMin = HistoryWindowMin,
                heartbeatMinMinutes = HeartbeatMinMinutes,
                heartbeatMaxMinutes = HeartbeatMaxMinutes,
                asleep = inner.Asleep,
                idle = inner.Idle,
                nextHeartbeatUnixMs = HeartbeatLogic.NextDueUnixMs(Store, ConversationId)
            };
        }

        /// <summary>WebUI 只读监视台：把当前身体、内心、心跳、最近判断和生活上下文集中成一份快照。</summary>
        public object LiveState()
        {
            var now = DateTimeOffset.Now;
            var pair = Store.LoadPairIdentity();
            var inner = SubjectRuntimeLogic.View(Store, ConversationId, ConversationId, false);
            var body = MouthLogic.LoadState(DataDirectory);
            var life = liveServices == null || liveServices.LifeState == null
                ? new LifeStateData { conversation_id = ConversationId, location = body.scene }
                : liveServices.LifeState.Load(ConversationId);
            var due = HeartbeatLogic.NextDueUnixMs(Store, ConversationId);
            var plan = HeartbeatLogic.NextPlan(Store, ConversationId);
            var decision = LastTurn == null ? LoadLatestMindDecision() : LastTurn.MindDecision;
            var dayBoundary = MemoryDayLogic.CurrentStart(now);
            var dayKey = dayBoundary.ToString("yyyy-MM-dd");
            var lastMoments = Store.GetRecentMoments(ConversationId, 18)
                .Select(x => new
                {
                    x.Id,
                    role = EnvironmentLogic.MomentSpeaker(x, pair),
                    x.Content,
                    x.SourcePluginId,
                    x.MemoryStatus,
                    x.CreatedUnixMs
                }).ToList();
            var entries = DayTrajectoryOverviewLogic.Read(Store, ConversationId, dayKey);
            var trajectoryGroups = DayTrajectoryLogic.OverviewGroups(entries, now);
            var trajectoryReading = LifeReadingBudgetLogic.TrajectoryReading(Store, ConversationId, dayKey, entries);
            var trajectoryReadingGroups = trajectoryReading == null ? null : DayTrajectoryLogic.OverviewGroups(trajectoryReading, now);
            var today = Store.GetTodayNewItemsByDay(ConversationId, dayKey);
            var todayReading = LifeReadingBudgetLogic.TodayNewReading(Store, ConversationId, dayKey, today);
            var latest = LastTurnPayload();
            return new
            {
                hostTime = now.ToString("O"),
                username = pair.Username,
                assname = pair.Assname,
                body = new
                {
                    scene = BodySceneValues.Label(life.location),
                    sceneKey = BodySceneValues.Normalize(life.location),
                    activity = life.activity ?? string.Empty,
                    activityDetail = life.activity_detail ?? string.Empty,
                    activeBody = body.active_body ?? string.Empty
                },
                lifeState = new
                {
                    location = BodySceneValues.Normalize(life.location),
                    locationLabel = BodySceneValues.Label(life.location),
                    activity = life.activity ?? string.Empty,
                    activityDetail = life.activity_detail ?? string.Empty,
                    locationSource = life.location_source ?? string.Empty,
                    activitySource = life.activity_source ?? string.Empty,
                    locationUpdatedUnixMs = life.location_updated_unix_ms,
                    activityUpdatedUnixMs = life.activity_updated_unix_ms,
                    activityStartedUnixMs = life.activity_started_unix_ms
                },
                runtime = new
                {
                    state = InnerLifeLogic.PresenceLabel(inner),
                    inner.Narrative,
                    inner.Mood,
                    inner.Revision,
                    inner.RelationshipLens,
                    inner.OngoingActivity,
                    sharedScene = inner.OngoingActivity,
                    inner.Asleep,
                    inner.Idle,
                    attention = InnerLifeLogic.LiveAttention(inner, now.ToUnixTimeMilliseconds()).Take(3)
                        .Select(x => new { kind = x.kind ?? string.Empty, content = x.content ?? string.Empty, updatedUnixMs = x.UpdatedUnixMs }).ToList(),
                    inner.SnapshotId,
                    inner.SourceMomentId,
                    inner.UpdatedUnixMs
                },
                heartbeat = new
                {
                    enabled = due.HasValue,
                    dueUnixMs = due,
                    dueInSeconds = due.HasValue ? Math.Max(0, (due.Value - now.ToUnixTimeMilliseconds()) / 1000) : 0,
                    minMinutes = HeartbeatMinMinutes,
                    maxMinutes = HeartbeatMaxMinutes,
                    nextPlan = plan
                },
                decision = PublicMindDecision(decision),
                latestTurn = latest,
                context = new
                {
                    day = dayKey,
                    trajectory = DayTrajectoryLogic.FormatGroups(trajectoryGroups),
                    trajectoryGroups,
                    trajectoryReadingGroups,
                    trajectoryReading = trajectoryReadingGroups == null ? null : DayTrajectoryLogic.FormatGroups(trajectoryReadingGroups),
                    todayNewItems = today.Select(x => new { x.Content, x.SourceMomentId, x.CreatedUnixMs }).ToList(),
                    todayNewReadingItems = todayReading?.Select(x => new
                    {
                        x.Content, SourceMomentId = x.SourceMomentIds.FirstOrDefault(), x.SourceMomentIds, x.CreatedUnixMs
                    }).ToList(),
                    todayNewReading = todayReading == null ? null : string.Join("\n", todayReading.Select(x => x.Content)),
                    ladderReading = LadderContextLogic.Reading(Store.GetAllLadderItems(), now),
                    recentMoments = lastMoments
                }
            };
        }

        private MindDecisionData LoadLatestMindDecision()
        {
            var reviews = Store.GetRecentTurnReviews(ConversationId, 1);
            if (reviews.Count == 0 || string.IsNullOrWhiteSpace(reviews[reviews.Count - 1].PayloadJson)) return null;
            try
            {
                var snapshot = TraceJson.FromJson<TurnPayloadSnapshotData>(reviews[reviews.Count - 1].PayloadJson);
                return snapshot == null ? null : snapshot.agent_decision ?? snapshot.mind_decision;
            }
            catch { return null; }
        }

        private static object PublicMindDecision(MindDecisionData decision)
        {
            if (decision == null) return null;
            decision = MindLogic.Normalize(decision);
            return new
            {
                step = (decision as AgentStepData)?.step,
                affect = (decision as AgentStepData)?.affect,
                updatedFields = (decision as AgentStepData)?.state_fields,
                goalUpdates = ((decision as AgentStepData)?.applied_goal_updates ?? (decision as AgentStepData)?.goal_updates)?.Select(x => new { x.operation, x.kind, x.content }),
                beat = decision.beat,
                tags = decision.ParseTags(),
                query = decision.query ?? string.Empty,
                mood = decision.mood ?? string.Empty,
                moodChanged = decision is AgentStepData agent ? agent.HasStateField("mood") && !string.IsNullOrWhiteSpace(agent.mood) : decision.mood_changed,
                archive = decision.archive,
                newFact = decision.new_fact ?? string.Empty,
                leave = decision.leave ?? string.Empty,
                note = decision.note ?? string.Empty,
                today = decision.today ?? string.Empty,
                inner = decision.inner ?? string.Empty,
                scene = decision.SceneValue(),
                location = decision.LocationValue(),
                activity = decision.activity ?? string.Empty,
                activityDetail = decision.activity_detail ?? string.Empty,
                stateForce = decision.state_force,
                attention = decision.ParseAttention(),
                review = decision.review,
                cognition = decision.cognition ?? string.Empty,
                speak = decision.speak,
                heartbeatIntent = decision.heartbeat_intent ?? string.Empty,
                nextHeartbeatPlan = decision.next_heartbeat_plan ?? string.Empty,
                sleep = decision.sleep,
                nextHeartbeatMinutes = decision.next_heartbeat_minutes,
                sticker = decision.sticker ?? string.Empty,
                image = decision.image ?? string.Empty
            };
        }

        public Task<ChatTurnResultData> PostMomentAsync(string text, CancellationToken cancellationToken) =>
            PostInputAsync(text, null, null, cancellationToken);

        public async Task<object> StartWxxzAsync(bool privateSession, CancellationToken token)
        {
            await gate.WaitAsync(token);
            try
            {
                if (!Plugins.GetPlugins().Any(x => x.Id == WxxzPlatform.Id && x.Enabled))
                    throw new InvalidOperationException("WXXZ 插件未启用。");
                return await Wxxz.StartAsync(privateSession, token);
            }
            finally { gate.Release(); }
        }

        public Task<ChatTurnResultData> PostWxxzAsync(string text, string sessionId, string requestId, CancellationToken token, string captureId = null) =>
            PostInputAsync(text, sessionId ?? "", requestId, token, captureId);

        private async Task<string> StartManagedWxxzCallAsync(string session,bool wake,CancellationToken token)
        {
            await gate.WaitAsync(token);
            try
            {
                if(!Plugins.GetPlugins().Any(x=>x.Id==WxxzPlatform.Id && x.Enabled)) throw new InvalidOperationException("WXXZ 插件未启用。");
                Wxxz.ValidateCallStart(session,wake,background:true);
            }
            finally {gate.Release();}
            // Pre-generation never captures or plays. Keep the Soul gate free during GPU work.
            if(wake && Wxxz.ShouldPrepareWakeAudio) await Wxxz.PrepareWakeAudioAsync(token,monitorStarting:true);
            await gate.WaitAsync(token);
            try
            {
                if(!Plugins.GetPlugins().Any(x=>x.Id==WxxzPlatform.Id && x.Enabled)) throw new InvalidOperationException("WXXZ 插件未启用。");
                var result=JsonSerializer.SerializeToElement(await Wxxz.StartCallAsync(session,token,wake,background:true));
                if(WxxzDevice.Starting)
                {
                    try{await WxxzDevice.ConfirmStartAsync(token);}
                    catch{await Wxxz.StopCallAsync(result.GetProperty("callId").GetString(),CancellationToken.None);throw;}
                }
                return result.GetProperty("callId").GetString();
            }
            finally {gate.Release();}
        }
        private async Task<JsonElement> ListenManagedWxxzAsync(string session,string call,CancellationToken admissionToken,CancellationToken lifetimeToken)
        {
            // USB/VAD/ASR waits run outside the Soul gate. Stop still cancels the exact board listen ID.
            admissionToken.ThrowIfCancellationRequested();
            var capture=await Wxxz.CaptureCallAsync(session,call,lifetimeToken,background:true);
            await gate.WaitAsync(admissionToken);
            try
            {
                admissionToken.ThrowIfCancellationRequested();
                if(!Plugins.GetPlugins().Any(x=>x.Id==WxxzPlatform.Id && x.Enabled)) throw new InvalidOperationException("WXXZ 插件未启用。");
                return JsonSerializer.SerializeToElement(await Wxxz.CompleteCallAsync(capture,lifetimeToken));
            }
            finally {gate.Release();}
        }
        private async Task<bool> ReplyManagedWxxzAsync(string session,string call,string text,string capture,CancellationToken lifetimeToken)
        {
            var previous=Wxxz.DeliveryState();
            var result=await PostInputAsync(text,session,Guid.NewGuid().ToString(),lifetimeToken,capture,call);
            var delivered=Wxxz.DeliveryState();
            return delivered.id!=previous.id ? delivered.display=="completed" && delivered.audio=="completed"
                : string.IsNullOrWhiteSpace(result.Reply);
        }
        public async Task<object> StartWxxzMonitorAsync(string session,bool wake,CancellationToken token)
        {
            await WxxzMonitor.StartAsync(session,wake,token);
            return Wxxz.Status();
        }
        private async Task DeviceWxxzActionAsync(string action,CancellationToken token)
        {
            if(action=="stop")
            {
                deviceManualCancel?.Cancel();
                if(Wxxz.ManualRecording&&deviceManualTask.IsCompleted)
                    await StopManualWxxzAsync(Wxxz.SessionId,true,token);
                await WxxzMonitor.StopAsync();
                if(Wxxz.HasCall)await Wxxz.StopCallAsync(Wxxz.ActiveCallId,token);
                return;
            }
            if(action=="finish")
            {
                if(Wxxz.ManualRecording&&deviceManualTask.IsCompleted)
                {
                    deviceManualCancel?.Dispose();deviceManualCancel=new();
                    deviceManualTask=CompleteDeviceManualAsync(Wxxz.SessionId,deviceManualCancel.Token);
                }
                return;
            }
            if(action=="record")
            {
                if(!deviceManualTask.IsCompleted)throw new InvalidOperationException("上一段录音仍在处理。");
                if(Wxxz.SessionId==null)await StartWxxzAsync(false,token);
                await WxxzDevice.ConfirmStartAsync(token);
                await StartManualWxxzAsync(Wxxz.SessionId,token);
                return;
            }
            if(action!="start")throw new InvalidOperationException("未知设备操作。");
            if(WxxzMonitor.IsActive||Wxxz.HasCall)throw new InvalidOperationException("现有通话尚未收尾，请稍后重新开始。");
            // A physical start uses a public scene unless the administrator already opened a private one.
            if(Wxxz.SessionId==null)await StartWxxzAsync(false,token);
            await StartWxxzMonitorAsync(Wxxz.SessionId,false,token);
        }
        private async Task CompleteDeviceManualAsync(string session,CancellationToken token)
        {
            try
            {
                var capture=await StopManualWxxzAsync(session,false,token);
                token.ThrowIfCancellationRequested();
                if(capture.captureId!=null)
                    await PostWxxzAsync(capture.text,session,Guid.NewGuid().ToString("N"),token,capture.captureId);
            }
            catch(OperationCanceledException){Wxxz.Diagnostics.Add("manual","cancelled","本段处理已取消，未自动重发。");}
            catch(Exception error){Wxxz.Diagnostics.Add("manual","failed",error is InvalidOperationException
                ? error.Message : "整段录音处理未确认完成，请查看运行日志；未自动重发。");}
        }
        public async Task<object> StopWxxzMonitorAsync(string expectedId)
        {
            await WxxzMonitor.StopAsync(expectedId);
            return Wxxz.Status();
        }
        public async Task<object> StopWxxzCallAsync(string call,CancellationToken token)
        {
            var monitor=WxxzMonitor.Status();
            if(monitor.active && monitor.callId==call) await WxxzMonitor.StopAsync(monitor.id);
            else await Wxxz.StopCallAsync(call,token);
            return Wxxz.Status();
        }
        public async Task<object> DisconnectWxxzAsync(CancellationToken token)
        {
            await WxxzMonitor.StopAsync();
            await WxxzMonitor.WaitAsync(token);
            return await ExclusiveAsync(()=>{Wxxz.Shutdown();return Wxxz.Status();},token);
        }

        public async Task<object> ListenWxxzAsync(string sessionId, CancellationToken token)
        {
            await gate.WaitAsync(token);
            try
            {
                if (!Plugins.GetPlugins().Any(x => x.Id == WxxzPlatform.Id && x.Enabled))
                    throw new InvalidOperationException("WXXZ 插件未启用。");
                return await Wxxz.ListenAsync(sessionId, token);
            }
            finally { gate.Release(); }
        }
        public async Task<object> StartManualWxxzAsync(string sessionId, CancellationToken token)
        {
            await gate.WaitAsync(token);
            try
            {
                if(!Plugins.GetPlugins().Any(x=>x.Id==WxxzPlatform.Id&&x.Enabled))throw new InvalidOperationException("WXXZ 插件未启用。");
                return await Wxxz.StartManualAsync(sessionId,token);
            }
            finally {gate.Release();}
        }
        public async Task<WxxzPlatform.ManualCapture> StopManualWxxzAsync(string sessionId, bool cancel, CancellationToken token)
        {
            await gate.WaitAsync(token);
            try {return await Wxxz.StopManualAsync(sessionId,cancel,token);}
            finally {gate.Release();}
        }

        public async Task<object> VoiceWxxzAsync(string action, string sessionId, string callId, bool restart, CancellationToken token, string requestId = null, int? sampleNumber = null, bool wakeMode = false)
        {
            await gate.WaitAsync(token);
            try
            {
                if (!Plugins.GetPlugins().Any(x => x.Id == WxxzPlatform.Id && x.Enabled))
                    throw new InvalidOperationException("WXXZ 插件未启用。");
                return action switch
                {
                    "enroll" => await Wxxz.EnrollAsync(sessionId, restart, token, sampleNumber, requestId),
                    "speech_test" => await Wxxz.TestSpeechAsync(sessionId, token),
                    "check" => await Wxxz.CheckVoiceAsync(sessionId, requestId, token),
                    "start" => await Wxxz.StartCallAsync(sessionId, token, wakeMode),
                    "listen" => await Wxxz.ListenCallAsync(sessionId, callId, token),
                    _ => throw new ArgumentException("无效的WXXZ语音请求。")
                };
            }
            finally { gate.Release(); }
        }

        private async Task<ChatTurnResultData> PostInputAsync(string text, string wxxzSession, string requestId, CancellationToken cancellationToken, string captureId = null, string backgroundCall = null)
        {
            if (string.IsNullOrWhiteSpace(text))
                throw new InvalidOperationException("Moment 内容不能为空。");
            var rawClient = Providers.CreateCurrentClient(Emit);
            if (rawClient == null)
                throw new InvalidOperationException(
                    "供应商「" + Providers.CurrentId + "」还没有 API Key，先在「大脑 · LLM」里填上再开口。");
            var traceId = NewTraceId();
            var client = new TimedLlmClient(rawClient, traceId, Emit);
            var queueTimer = Stopwatch.StartNew();
            EmitTiming(traceId, "本地对话接收，等待运行锁");
            ChatTurnResultData completed = null;
            KernelLogic.DeferredTurnWork deferred = null;
            var wxxzAccepted = false;
            await gate.WaitAsync(cancellationToken);
            try
            {
                EmitTiming(traceId, "本地对话取得运行锁", queueTimer.ElapsedMilliseconds);
                var chat = new KernelLogic(Store, client, Plugins);
                ChatTurnResultData result;
                if (wxxzSession == null)
                    result = await chat.ChatAsync(ConversationId, text.Trim(), "dialogue.receive",
                        HistoryWindowMax, cancellationToken, traceId, HistoryWindowAlign);
                else
                {
                    if (!Plugins.GetPlugins().Any(x => x.Id == WxxzPlatform.Id && x.Enabled))
                        throw new InvalidOperationException("WXXZ 插件未启用。");
                    var source = Wxxz.Receive(wxxzSession, requestId, text, Store.LoadPairIdentity().Username, ConversationId, captureId,backgroundCall);
                    wxxzAccepted = true;
                    source.TraceId = traceId;
                    result = await chat.ProcessPluginEventAsync(ConversationId, source, HistoryWindowMax,
                        cancellationToken, HistoryWindowAlign);
                }
                deferred = chat.TakeDeferredWork();
                QueueStateMaintenance(chat.TakeStateMaintenanceWork());
                Providers.Protection.ObserveTurnFailures(result);
                LastTurn = result;
                foreach (var memoryResult in result.ContributionResults
                             .Where(x => x != null && x.CapabilityId == "memory.activate"))
                    Emit("记忆神经：" + memoryResult.Status + " | " + memoryResult.Summary);
                RebuildOntology();
                EmitTiming(traceId, "本地输入处理完成", detail: "输入字符：" + text.Length);
                completed = result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) when (backgroundCall!=null && !wxxzAccepted) { throw; }
            catch (Exception error)
            {
                Providers.Protection.Report("dialogue", "对话处理", error);
                throw;
            }
            finally { if (wxxzAccepted) Wxxz.CompleteResponse(success:completed!=null); gate.Release(); }
            QueueDeferredTurn(deferred);
            return completed;
        }

        public async Task PollBackgroundAsync(CancellationToken cancellationToken)
        {
            if (AutomaticWorkPaused) return;
            if (!Store.LoadPairIdentity().IsComplete) return;
            var rawClient = Providers.CreateCurrentClient(Emit);
            if (rawClient == null)
            {
                Providers.Protection.Report("dialogue", "对话处理", new InvalidOperationException("模型 API Key 尚未填写"));
                return;
            }
            var lockTimer = Stopwatch.StartNew();
            await gate.WaitAsync(cancellationToken);
            try
            {
                if (pendingBackground.Count == 0)
                    foreach (var item in Plugins.PollBackgroundServices(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
                        pendingBackground.Enqueue(item);
                while (pendingBackground.Count > 0)
                {
                    var source = pendingBackground.Dequeue();
                    if (source.PluginId == "builtin.time" && source.ExternalEventId?.StartsWith("schedule:", StringComparison.Ordinal) == true &&
                        Store.WasScheduleRetracted(source.ExternalEventId.Split(':')[1], source.ParentMomentId,
                            HeartbeatLogic.IsHeartbeatOrLegacyContinue(source.Content))) continue;
                    if (string.IsNullOrWhiteSpace(source.TraceId)) source.TraceId = NewTraceId();
                    var queueMs = source.OccurredUnixMs <= 0
                        ? 0
                        : Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - source.OccurredUnixMs);
                    EmitTiming(source.TraceId, "后台收件箱取出",
                        detail: "queue=" + queueMs + " ms｜lock=" + lockTimer.ElapsedMilliseconds + " ms");
                    var client = new TimedLlmClient(Providers.CreateCurrentClient(Emit), source.TraceId, Emit);
                    var chat = new KernelLogic(Store, client, Plugins);
                    var result = await chat.ProcessPluginEventAsync(
                        string.IsNullOrWhiteSpace(source.ConversationId)
                            ? ConversationId : source.ConversationId,
                        source, HistoryWindowMax, cancellationToken, HistoryWindowAlign);
                    QueueDeferredTurn(chat.TakeDeferredWork());
                    QueueStateMaintenance(chat.TakeStateMaintenanceWork());
                    Providers.Protection.ObserveTurnFailures(result);
                    LastTurn = result;
                    RebuildOntology();
                    EmitTiming(source.TraceId, "后台输入处理完成", detail: "来源：" + source.PluginId);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                Providers.Protection.Report("dialogue", "对话与主动联系", error);
                throw;
            }
            finally { gate.Release(); }
        }

        public Task NotifyFailuresAsync(CancellationToken token)
        {
            var adapter = liveServices.PlatformAdapters.FirstOrDefault(x => x.PlatformId == "builtin.onebot");
            return FailureNotifications.SendPendingAsync(Providers.Protection,
                adapter != null && liveServices.Platforms.List().Any(x => x.Id == "onebot" && SafeConnected(x)),
                Store.LoadPluginDocument("builtin.onebot", "last_session"),
                (action, args, ct) => adapter.CallActionAsync(action, args, ct), Emit, token);
        }

        /// <summary>
        /// 日终复盘成功后：后半夜窗口里，把当天余温漏一句给她。空天、过了窗口或已经留过，都沉默。
        /// </summary>
        public async Task TrySpeakNightResidueAsync(string dayKey, CancellationToken cancellationToken)
        {
            if (!Store.LoadPairIdentity().IsComplete) return;
            var now = DateTimeOffset.Now;
            var decision = NightResidueLogic.Evaluate(Store, ConversationId, dayKey, now);
            Emit("夜间余温：" + dayKey + "｜" + decision.Action + "｜" + decision.Reason);
            if (!string.IsNullOrWhiteSpace(decision.RememberStatus))
                NightResidueLogic.Remember(Store, dayKey, decision.RememberStatus);
            if (!decision.ShouldSpeak) return;

            var rawClient = Providers.CreateCurrentClient(Emit);
            if (rawClient == null)
            {
                Emit("夜间余温：开口槽还没有 API Key，这一次先不留。");
                return;
            }

            var traceId = NewTraceId();
            var lockTimer = Stopwatch.StartNew();
            await gate.WaitAsync(cancellationToken);
            try
            {
                EmitTiming(traceId, "夜间余温取得运行锁", lockTimer.ElapsedMilliseconds);
                var source = NightResidueLogic.CreateTrigger(ConversationId, dayKey, traceId);
                var client = new TimedLlmClient(rawClient, traceId, Emit);
                var chat = new KernelLogic(Store, client, Plugins);
                var result = await chat.ProcessPluginEventAsync(
                    ConversationId, source, HistoryWindowMax, cancellationToken, HistoryWindowAlign);
                QueueDeferredTurn(chat.TakeDeferredWork());
                QueueStateMaintenance(chat.TakeStateMaintenanceWork());
                Providers.Protection.ObserveTurnFailures(result);
                LastTurn = result;
                RebuildOntology();
                Emit("夜间余温已处理：" + (string.IsNullOrWhiteSpace(result.Reply)
                    ? result.DecisionSummary
                    : Truncate(result.Reply, 40)));
            }
            catch (Exception exception)
            {
                Emit("夜间余温失败：" + exception.Message);
            }
            finally { gate.Release(); }
        }

        // 构造时或维护任务提交锁内调用；只整理已有记录，不通过聊天/心跳入口。
        private void QueueStartupOverview()
        {
            try
            {
                var work = DayTrajectoryOverviewLogic.PrepareStartup(liveServices, ConversationId);
                if (work == null) return;
                QueueDeferredTurn(new KernelLogic.DeferredTurnWork(work.TraceId, async token =>
                {
                    var commit = await work.AnalyzeAsync(token);
                    if (commit == null) return null;
                    return async commitToken =>
                    {
                        await commit(commitToken);
                        QueueStartupOverview();
                    };
                }, maintenance: true));
            }
            catch (Exception error) { EmitTiming("startup-overview", "启动时概览整理未安排", 0, error.GetType().Name); }
        }

        private void QueueStartupReading()
        {
            try
            {
                var work = LifeReadingBudgetLogic.PrepareStartup(liveServices, ConversationId);
                if (work == null) return;
                QueueDeferredTurn(work);
            }
            catch (Exception error) { EmitTiming("startup-reading", "启动时阅读篇幅未安排", 0, error.GetType().Name); }
        }

        private void QueueStateMaintenance(KernelLogic.DeferredTurnWork work)
        {
            if (work != null && !disposed) stateMaintenanceTurns.Writer.TryWrite(work);
        }

        private void QueueDeferredTurn(KernelLogic.DeferredTurnWork work)
        {
            if (work == null || disposed) return;
            if ((work.Maintenance ? maintenanceTurns : deferredTurns).Writer.TryWrite(work))
                EmitTiming(work.TraceId, "轮后任务入队", 0);
            else
                EmitTiming(work.TraceId, "轮后任务入队失败", 0);
        }

        /// <summary>
        /// 轮后慢任务（生图等）完全不持有对话 gate；只有发图入库时重新取锁。
        /// 单读者按入队顺序提交，避免和下一轮对话抢 SQLite。
        /// </summary>
        private async Task RunDeferredTurnLoopAsync(ChannelReader<KernelLogic.DeferredTurnWork> reader, CancellationToken cancellationToken)
        {
            try
            {
                while (await reader.WaitToReadAsync(cancellationToken))
                {
                    KernelLogic.DeferredTurnWork work;
                    while (reader.TryRead(out work))
                    {
                        Func<CancellationToken, Task> commit;
                        try
                        {
                            commit = await work.AnalyzeAsync(cancellationToken);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            return;
                        }
                        catch (Exception exception)
                        {
                            EmitTiming(work.TraceId, "轮后任务失败", 0,
                                exception.GetType().Name + ": " + exception.Message);
                            continue;
                        }
                        if (commit == null) continue;

                        await gate.WaitAsync(cancellationToken);
                        try
                        {
                            await commit(cancellationToken);
                            RebuildOntology();
                        }
                        catch (Exception exception)
                        {
                            EmitTiming(work.TraceId, "轮后任务提交失败", 0,
                                exception.GetType().Name + ": " + exception.Message);
                        }
                        finally
                        {
                            gate.Release();
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // 宿主关闭。
            }
        }

        internal RecentEventLog.Subscription SubscribeEvents() => eventLog.Subscribe();

        public void Emit(string message)
        {
            eventLog.Emit(message);
        }

        private void EmitTiming(string traceId, string stage, long? elapsedMs = null, string detail = null)
        {
            liveServices?.LogTiming(traceId, stage, elapsedMs, detail);
        }

        private static string NewTraceId()
        {
            return Guid.NewGuid().ToString("N").Substring(0, 8);
        }

        public async Task RefreshMemoryTopicsAsync(CancellationToken token)
        {
            await gate.WaitAsync(token);
            try { RebuildOntology(); }
            finally { gate.Release(); }
        }

        public void RebuildOntology()
        {
            var ontology = LifeTagVectorLogic.BuildOntology(
                Store, CoreVectorOntologyFactory.Create(Store.LoadPairIdentity()));
            vectorStore.UpsertOntology(ontology);
            router.Build(ontology);
        }

        public object LastTurnPayload()
        {
            var turn = LastTurn;
            if (turn == null)
            {
                var reviews = Store.GetRecentTurnReviews(ConversationId, 1);
                if (reviews.Count == 0) return null;
                var review = reviews[reviews.Count - 1];
                TurnPayloadSnapshotData snapshot = null;
                if (!string.IsNullOrWhiteSpace(review.PayloadJson))
                {
                    try { snapshot = TraceJson.FromJson<TurnPayloadSnapshotData>(review.PayloadJson); }
                    catch { snapshot = null; }
                }
                return new
                {
                    reply = "",
                    brainMode = review.BrainMode,
                    brainIntent = review.BrainIntent,
                    decisionSummary = review.DecisionSummary,
                    capabilitySummary = review.CapabilitySummary,
                    facetSummary = review.FacetSummary,
                    mindDecision = PublicMindDecision(snapshot == null ? null : snapshot.agent_decision ?? snapshot.mind_decision),
                    blocks = snapshot == null
                        ? new List<object>()
                        : snapshot.blocks.Select(x => new { x.facet_id, x.title, x.content })
                            .Cast<object>().ToList(),
                    facetOutputs = new List<object>(),
                    results = snapshot == null
                        ? new List<object>()
                        : snapshot.results.Select(x => new
                        {
                            CapabilityId = x.capability_id,
                            Status = x.status,
                            Summary = x.summary,
                            Payload = x.payload
                        }).Cast<object>().ToList()
                };
            }
            return new
            {
                reply = turn.Reply,
                brainMode = turn.BrainMode,
                brainIntent = turn.BrainIntent,
                decisionSummary = turn.DecisionSummary,
                mindDecision = PublicMindDecision(turn.MindDecision),
                blocks = turn.ContextBlocks.Select(x => new { x.FacetId, x.Title, x.Content }).ToList(),
                facetOutputs = turn.FacetOutputs.Select(x => new { x.facet_id, x.changed, x.summary }).ToList(),
                results = turn.ContributionResults.Select(x => new { x.CapabilityId, x.Status, x.Summary, x.Payload }).ToList()
            };
        }

        public object PublicProvider(LlmProviderRecord record)
        {
            if (record == null) return null;
            return new
            {
                record.id,
                record.type,
                record.displayName,
                record.baseUrl,
                record.model,
                record.voice,
                hasApiKey = !string.IsNullOrWhiteSpace(record.apiKey),
                decisionMode = record.decisionMode ?? "direct",
                hasRelayKey = !string.IsNullOrWhiteSpace(record.relayKey),
                record.temperature,
                record.topP,
                record.maxTokens,
                timeout = record.timeout <= 0 ? 120 : record.timeout,
                transientRetries = record.transientRetries,
                proxy = record.proxy ?? string.Empty,
                record.thinkingEnabled,
                record.reasoningEffort,
                current = string.Equals(record.id, Providers.CurrentId, StringComparison.OrdinalIgnoreCase),
                models = (record.models ?? new List<LlmModelEntry>()).Select(m => new
                {
                    m.id,
                    m.enabled,
                    roles = m.roles ?? new List<string>()
                }).ToList()
            };
        }

        public object PublicSlots()
        {
            var slots = Providers.Slots();
            return new
            {
                chat = PublicSlot(slots, LlmSlotNames.Chat),
                jev = PublicSlot(slots, LlmSlotNames.Jev),
                review = PublicSlot(slots, LlmSlotNames.Review),
                multimodal = PublicSlot(slots, LlmSlotNames.Multimodal),
                image = PublicSlot(slots, LlmSlotNames.Image),
                speech = PublicSlot(slots, LlmSlotNames.Speech)
            };
        }

        private static object PublicSlot(Dictionary<string, LlmSlotRef> slots, string name)
        {
            LlmSlotRef value;
            if (slots == null || !slots.TryGetValue(name, out value) || value == null)
                return new { providerId = string.Empty, model = string.Empty };
            return new
            {
                providerId = value.providerId ?? string.Empty,
                model = value.model ?? string.Empty
            };
        }

        private static List<object> NumberWithinKind(IReadOnlyList<LadderItemRecord> items)
        {
            var result = new List<object>();
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var item in items ?? Array.Empty<LadderItemRecord>())
            {
                var kind = string.IsNullOrWhiteSpace(item.ListKind) ? "event" : item.ListKind;
                var next = seen.TryGetValue(kind, out var count) ? count + 1 : 1;
                seen[kind] = next;
                result.Add(new
                {
                    rank = next,
                    label = item.Label,
                    reason = item.Reason ?? string.Empty,
                    kind
                });
            }
            return result;
        }

        /// <summary>记忆页上的完整榜：昨天日榜 10，周、月、年、永久各 3。runtime 另按注入名额截短。</summary>
        public object LadderStatus()
        {
            return LadderContextLogic.Boards(Store.GetAllLadderItems(), DateTimeOffset.Now)
                .Select(board => new
                {
                    tier = board.Tier,
                    name = board.Title,
                    period = board.PeriodKey,
                    items = NumberWithinKind(board.Items)
                }).ToList();
        }

        /// <summary>今天的轨迹（逐条保存，按北京时间 04:00 切换记忆日）。</summary>
        public object DayTrajectoryStatus()
        {
            var dayKey = MemoryDayLogic.CurrentDayKey(DateTimeOffset.Now);
            var record = DayTrajectoryLogic.Read(Store, ConversationId, dayKey);
            return new
            {
                day = dayKey,
                text = record == null ? string.Empty : record.Text ?? string.Empty
            };
        }

        /// <summary>身体路由（层、同层分数、当前激活）。</summary>
        public object MouthStatus()
        {
            return MouthLogic.Describe(DataDirectory, liveServices);
        }

        public object SaveMouths(string scene, string activeBody, IEnumerable<MouthRankEntry> items)
        {
            MouthLogic.SaveRouting(DataDirectory, scene, activeBody, items);
            if (!string.IsNullOrWhiteSpace(scene) && liveServices != null && liveServices.LifeState != null)
                liveServices.LifeState.Update(ConversationId, new LifeStatePatchData
                {
                    location = scene,
                    source = LifeStateSourceValues.User,
                    source_id = "webui",
                    force = true
                });
            Emit("身体路由已保存");
            return MouthStatus();
        }

        public object LifeStateStatus()
        {
            var state = liveServices == null || liveServices.LifeState == null
                ? new LifeStateData { conversation_id = ConversationId }
                : liveServices.LifeState.Load(ConversationId);
            return new
            {
                conversationId = state.conversation_id,
                location = BodySceneValues.Normalize(state.location),
                locationLabel = BodySceneValues.Label(state.location),
                activity = state.activity ?? string.Empty,
                activityDetail = state.activity_detail ?? string.Empty,
                locationSource = state.location_source ?? string.Empty,
                activitySource = state.activity_source ?? string.Empty,
                locationUpdatedUnixMs = state.location_updated_unix_ms,
                activityUpdatedUnixMs = state.activity_updated_unix_ms,
                activityStartedUnixMs = state.activity_started_unix_ms
            };
        }

        public object UpdateLifeState(string location, string activity, string activityDetail,
            string source, string sourceId, bool force)
        {
            if (liveServices == null || liveServices.LifeState == null)
                throw new InvalidOperationException("生活状态存储未就绪。");
            var state = liveServices.LifeState.Update(ConversationId, new LifeStatePatchData
            {
                location = location,
                activity = activity,
                activity_detail = activityDetail,
                source = string.IsNullOrWhiteSpace(source) ? LifeStateSourceValues.User : source,
                source_id = string.IsNullOrWhiteSpace(sourceId) ? "webui" : sourceId,
                force = force
            });
            MouthLogic.SetScene(DataDirectory, state.location);
            Emit("生活状态已更新：" + BodySceneValues.Label(state.location) +
                 (string.IsNullOrWhiteSpace(state.activity) ? string.Empty : "｜" + state.activity));
            return LifeStateStatus();
        }

        /// <summary>平台列表（连接状态与运行详情，控制台展示）。</summary>
        public object PlatformStatus()
        {
            return liveServices == null
                ? new List<object>()
                : liveServices.Platforms.List().Select(x => new
                {
                    x.Id,
                    x.DisplayName,
                    connected = SafeConnected(x),
                    details = SafeDetails(x)
                }).ToList();
        }

        /// <summary>插件声明的 WebSocket 入口（宿主 HTTP 服务器逐个挂载）。</summary>
        public List<ITraceWebSocketEndpoint> WebSocketEndpoints()
        {
            if (liveServices == null) return new List<ITraceWebSocketEndpoint>();
            lock (liveServices.WebSocketEndpoints)
                return liveServices.WebSocketEndpoints.ToList();
        }

        /// <summary>按当前已加载插件解析端点；外部插件重扫后新连接会命中新实例。</summary>
        public ITraceWebSocketEndpoint FindWebSocketEndpoint(string path)
        {
            path = NormalizeEndpointPath(path);
            if (liveServices == null || string.IsNullOrEmpty(path)) return null;
            lock (liveServices.WebSocketEndpoints)
                return liveServices.WebSocketEndpoints.FirstOrDefault(x => x != null &&
                    string.Equals(NormalizeEndpointPath(x.Path), path, StringComparison.OrdinalIgnoreCase));
        }

        private static string NormalizeEndpointPath(string value)
        {
            var path = (value ?? string.Empty).Trim();
            if (path.Length > 1) path = path.TrimEnd('/');
            return path;
        }

        private static bool SafeConnected(PlatformHandle handle)
        {
            try { return handle != null && handle.IsConnected != null && handle.IsConnected(); }
            catch { return false; }
        }

        private static object SafeDetails(PlatformHandle handle)
        {
            try { return handle != null && handle.Details != null ? handle.Details() : null; }
            catch { return null; }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            deviceManualCancel?.Cancel();
            WxxzDevice?.Dispose();
            WxxzMonitor?.Dispose();
            try { deferredTurns.Writer.TryComplete(); } catch { /* ignored */ }
            try { maintenanceTurns.Writer.TryComplete(); } catch { /* ignored */ }
            try { stateMaintenanceTurns.Writer.TryComplete(); } catch { /* ignored */ }
            try { deferredCts.Cancel(); } catch { /* ignored */ }
            try { deferredWorker?.Wait(TimeSpan.FromSeconds(2)); } catch { /* ignored */ }
            try { maintenanceWorker?.Wait(TimeSpan.FromSeconds(2)); } catch { /* ignored */ }
            try { stateMaintenanceWorker?.Wait(TimeSpan.FromSeconds(2)); } catch { /* ignored */ }
            deferredCts.Dispose();
            try { externalPlugins?.Dispose(); } catch { /* ignored */ }
            Plugins.Dispose();
            Wxxz.Dispose();
            Store.Dispose();
            vectorStore.Dispose();
            if (encoder != null) encoder.Dispose();
            eventLog.Dispose();
        }

        private static string Truncate(string value, int max)
        {
            value = (value ?? string.Empty).Trim();
            return value.Length <= max ? value : value.Substring(0, max);
        }
    }

    /// <summary>角色运行设置；与调试分支目录一起隔离，不写进循的主数据库。</summary>
    public sealed class SoulRuntimeSettings
    {
        public int ContextInjectionCount { get; set; } = 6;
        public int HistoryWindowMax { get; set; }
        public int HistoryWindowAlign { get; set; }
        public int HeartbeatMinMinutes { get; set; } = HeartbeatLogic.DefaultMinMinutes;
        public int HeartbeatMaxMinutes { get; set; } = HeartbeatLogic.DefaultMaxMinutes;
        public bool HeartbeatRangeSpecified { get; set; }

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        };

        public static SoulRuntimeSettings Load(string path)
        {
            var settings = new SoulRuntimeSettings();
            if (File.Exists(path))
            {
                try
                {
                    var loaded = JsonSerializer.Deserialize<SoulRuntimeSettings>(
                        File.ReadAllText(path), JsonOptions);
                    if (loaded != null)
                    {
                        settings.ContextInjectionCount = loaded.ContextInjectionCount;
                        settings.HistoryWindowMax = loaded.HistoryWindowMax;
                        settings.HistoryWindowAlign = loaded.HistoryWindowAlign;
                        if (loaded.HeartbeatRangeSpecified)
                        {
                            var min = loaded.HeartbeatMinMinutes;
                            var max = loaded.HeartbeatMaxMinutes;
                            HeartbeatLogic.NormalizeRange(ref min, ref max);
                            settings.HeartbeatMinMinutes = min;
                            settings.HeartbeatMaxMinutes = max;
                            settings.HeartbeatRangeSpecified = true;
                        }
                    }
                }
                catch
                {
                    /* 损坏按默认值处理 */
                }
            }
            ApplyHistoryWindow(settings);
            return settings;
        }

        /// <summary>
        /// 旧文件只有 contextInjectionCount（窗口下限，默认 6）。
        /// 新文件写最高条数；没写过则 Max = 旧下限 + 滑动 - 1。
        /// </summary>
        private static void ApplyHistoryWindow(SoulRuntimeSettings settings)
        {
            var window = settings.HistoryWindowMax > 0
                ? CommonContextPackLogic.NormalizeHistoryWindow(
                    settings.HistoryWindowMax, settings.HistoryWindowAlign)
                : CommonContextPackLogic.FromLegacyInjectionCount(
                    settings.ContextInjectionCount, settings.HistoryWindowAlign);
            settings.HistoryWindowMax = window.Max;
            settings.HistoryWindowAlign = window.Align;
            settings.ContextInjectionCount = window.Min;
        }

        public void Save(string path)
        {
            File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
        }
    }

    /// <summary>记忆神经设置：向量拼装条数 + 子代理提供商槽。保存在数据目录 memory-nerve.json。</summary>
    public sealed class MemoryNerveSettings
    {
        public int TopK { get; set; } = 3;
        public string ProviderId { get; set; } = string.Empty;

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        };

        public static MemoryNerveSettings Load(string path)
        {
            var settings = new MemoryNerveSettings();
            if (File.Exists(path))
            {
                try
                {
                    var loaded = JsonSerializer.Deserialize<MemoryNerveSettings>(
                        File.ReadAllText(path), JsonOptions);
                    if (loaded != null)
                    {
                        settings.TopK = Math.Max(1, Math.Min(10, loaded.TopK));
                        settings.ProviderId = loaded.ProviderId ?? string.Empty;
                    }
                }
                catch
                {
                    /* 损坏按默认值处理 */
                }
            }
            return settings;
        }

        public void Save(string path)
        {
            File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
        }
    }
}
