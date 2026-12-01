using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TraceSoul2.Data;
using TraceSoul2.Host;
using TraceSoul2.Manager;
using TraceSoul2.Tools.Memory;

namespace TraceSoul2.Migrate
{
    /// <summary>迁移工具共享的运行时上下文：数据目录、主库、迁移库、LLM 提供商。</summary>
    public sealed class MigrationContext : IDisposable
    {
        public const string ConversationId = "tracesoul2";
        public const string ImportPluginId = "legacy.corememory.import";
        public static readonly TimeSpan ChinaOffset = TimeSpan.FromHours(8);

        public string DataDirectory { get; private set; }
        public string BrainframePath { get; private set; }
        public SqliteMemoryManager Store { get; private set; }
        public MigrationDb Migration { get; private set; }
        public LlmProviderStore Providers { get; private set; }
        public ILlmClient Llm { get; private set; }
        /// <summary>总结整理。未注入时沿用 <see cref="Llm"/>，供只替换判断客户端的检查使用。</summary>
        public ILlmClient Organize { get; private set; }
        public SqliteVectorManager Vectors { get; private set; }
        public ILifeStateStore LifeState { get; private set; }
        public string MigrationProviderId { get; private set; }
        public string MigrationModel { get; private set; }
        public IVectorEncoder CognitionEncoder { get; private set; }
        private OnnxBgeEncoder encoder;
        private ReviewBudgetClient budgetClient;
        private ReviewBudgetClient organizeBudget;
        private DecisionsClient reviewDecisionClient;
        public Func<JsonElement, JsonElement, CancellationToken, Task<JsonElement>> ReviewDecisionOverride { get; set; }
        public bool HasReviewDecision => ReviewDecisionOverride != null ||
            !string.IsNullOrWhiteSpace(Providers.Slots()[LlmSlotNames.Jev].providerId);
        public string ReviewDecisionIdentity => ReviewDecisionOverride != null ? "test" :
            TraceSoul2.Util.TraceJson.ToJson(Providers.Slots()[LlmSlotNames.Jev]);
        public void RequireReviewDecision()
        {
            if (ReviewDecisionOverride == null)
                reviewDecisionClient ??= Providers.CreateJevDecisionClient() ??
                    throw new InvalidOperationException("该日已使用JEV复盘，请恢复原生JEV配置；不会回退到生成模型执行操作。");
        }
        public async Task<JsonElement> DecideReviewAsync(JsonElement state, JsonElement questions, CancellationToken token)
        {
            RequireReviewDecision();
            DecisionsClient.ValidateQuestions(questions);
            (budgetClient as ReviewBudgetClient)?.ReserveDecision("3/4 JEV认知决策", token);
            var result = ReviewDecisionOverride != null ? await ReviewDecisionOverride(state, questions, token) :
                await reviewDecisionClient.DecideAsync(state, questions, reviewDecisionClient.Model, token);
            DecisionsClient.ValidateAnswers(result, questions);
            return result;
        }
        public void BeginReviewBudget(bool unbounded = false)
        {
            var state = new ReviewBudgetState
            {
                Limit = unbounded ? int.MaxValue : 256,
                Report = (calls, stage) => Migration.SetReviewStage(stage + "（本轮逻辑请求 " + calls + "）")
            };
            budgetClient = Llm == null ? null : new ReviewBudgetClient(Llm, state);
            var organizeInner = Organize ?? Llm;
            organizeBudget = organizeInner == null ? null : new ReviewBudgetClient(organizeInner, state);
        }

        public IVectorEncoder RequireCognitionEncoder() => CognitionEncoder ?? RequireEncoder();

        public static MigrationContext Create()
        {
            var dataDir = Environment.GetEnvironmentVariable("TRACESOUL2_DATA");
            if (string.IsNullOrWhiteSpace(dataDir))
                dataDir = TraceSoul2.Host.TraceHome.Resolve().SoulDirectory;
            dataDir = Path.GetFullPath(dataDir);
            Directory.CreateDirectory(dataDir);
            var context = new MigrationContext();
            context.DataDirectory = dataDir;
            context.BrainframePath = Path.Combine(dataDir, "tracesoul2-brainframe.sqlite3");
            context.Store = new SqliteMemoryManager(context.BrainframePath);
            context.LifeState = new JsonLifeStateStore(dataDir, context.Store.WasUtteranceTurnRetracted);
            // 迁移复盘跨度大，扩大候选窗口，防止早期事实被新事实挤出唤醒候选。
            context.Store.CandidateWindow = 2000;
            context.Migration = new MigrationDb(
                Path.Combine(dataDir, "migration.sqlite3"), context.BrainframePath, context.Store);
            context.Vectors = new SqliteVectorManager(
                Path.Combine(dataDir, "tracesoul2-vectors.sqlite3"));
            context.Providers = new LlmProviderStore(Path.Combine(dataDir, "llm-providers.json"));
            // 筛选、排序和最终卡片跟对话主模型。环境变量只替换这一路，不替换整理槽。
            context.MigrationProviderId = Environment.GetEnvironmentVariable("TRACESOUL2_MIGRATION_PROVIDER");
            context.MigrationModel = Environment.GetEnvironmentVariable("TRACESOUL2_MIGRATION_MODEL");
            context.Organize = context.Providers.CreateOrganizerClient();
            if (!string.IsNullOrWhiteSpace(context.MigrationProviderId))
            {
                context.Llm = context.Providers.CreateJudgmentClient(
                    context.MigrationProviderId, context.MigrationModel);
            }
            else
            {
                context.Llm = context.Providers.CreateJudgmentClient();
                if (context.Llm != null)
                {
                    context.MigrationProviderId = context.Llm.ProviderId;
                    context.MigrationModel = context.Llm.Model;
                }
                else
                    context.MigrationProviderId = context.Providers.CurrentId;
            }
            return context;
        }

        public ILlmClient CreateLlmClient()
        {
            return Providers.CreateJudgmentClient(MigrationProviderId, MigrationModel);
        }

        public ILlmClient CreateOrganizerClient() => Providers.CreateOrganizerClient();

        /// <summary>BGE 编码器按需加载（模型约 90MB，非向量命令不加载）。</summary>
        public OnnxBgeEncoder RequireEncoder()
        {
            if (encoder != null) return encoder;
            var modelDir = Path.Combine(AppContext.BaseDirectory, "Models", "BgeSmallZh");
            encoder = new OnnxBgeEncoder(
                Path.Combine(modelDir, "bge-small-zh-v1.5.onnx"),
                Path.Combine(modelDir, "vocab.txt"));
            return encoder;
        }

        public ILlmClient RequireLlm()
        {
            if ((budgetClient ?? Llm) == null)
                throw new InvalidOperationException(
                    "还没有可用的主模型或 API Key。筛选、排序和身份卡使用当前主模型。请先运行 Host 控制台保存提供商，"
                    + "或直接编辑 " + Path.Combine(DataDirectory, "llm-providers.json") + "。");
            return budgetClient ?? Llm;
        }

        public ILlmClient RequireOrganizer()
        {
            var client = organizeBudget ?? Organize ?? budgetClient ?? Llm;
            if (client == null)
                throw new InvalidOperationException(
                    "还没有可用的整理模型。请在 LLM 页选择整理槽，或先保存主模型。");
            return client;
        }

        public PairIdentity RequirePair()
        {
            var pair = Store.LoadPairIdentity();
            if (!pair.IsComplete)
                throw new InvalidOperationException(
                    "还没有保存两人名字。先运行：migrate seed-identity --username 用户名 --assname 角色名 --callname 称呼");
            return pair;
        }

        public void Dispose()
        {
            reviewDecisionClient?.Dispose();
            if (Migration != null) Migration.Dispose();
            if (Store != null) Store.Dispose();
            if (Vectors != null) Vectors.Dispose();
            if (encoder != null) encoder.Dispose();
        }
    }

    public static class CliArgs
    {
        public static string Value(string[] args, string name, string fallback = null)
        {
            for (var i = 0; i < args.Length - 1; i++)
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                    return args[i + 1];
            return fallback;
        }

        public static bool Flag(string[] args, string name)
        {
            return args.Any(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>按数据内时间（+08:00）解释的日期范围，两端都含。</summary>
    public sealed class DateRange
    {
        public DateTime? From { get; private set; }
        public DateTime? To { get; private set; }

        public static DateRange Parse(string[] args)
        {
            var range = new DateRange();
            var from = CliArgs.Value(args, "--from");
            var to = CliArgs.Value(args, "--to");
            if (!string.IsNullOrWhiteSpace(from))
                range.From = ParseDay(from);
            if (!string.IsNullOrWhiteSpace(to))
                range.To = ParseDay(to);
            if (range.From.HasValue && range.To.HasValue && range.From.Value > range.To.Value)
                throw new InvalidOperationException("--from 不能晚于 --to。");
            return range;
        }

        public static DateTime ParseDay(string value)
        {
            DateTime parsed;
            if (!DateTime.TryParseExact(value, "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
                throw new InvalidOperationException("日期必须是 yyyy-MM-dd：" + value);
            return parsed;
        }

        public bool Contains(DateTime day)
        {
            if (From.HasValue && day.Date < From.Value.Date) return false;
            if (To.HasValue && day.Date > To.Value.Date) return false;
            return true;
        }

        public long DayStartMs(DateTime day)
        {
            return new DateTimeOffset(day.Date.AddHours(DayBoundaryHour), MigrationContext.ChinaOffset)
                .ToUnixTimeMilliseconds();
        }

        public long DayEndMs(DateTime day)
        {
            return new DateTimeOffset(day.Date.AddDays(1).AddHours(DayBoundaryHour), MigrationContext.ChinaOffset)
                .ToUnixTimeMilliseconds();
        }

        /// <summary>记忆日边界：每天 04:00（+08:00）起算第二天；04:00 前的消息归前一天。</summary>
        public const int DayBoundaryHour = 4;

        public static string DayKey(long unixMs)
        {
            var shifted = DateTimeOffset.FromUnixTimeMilliseconds(unixMs)
                .ToOffset(MigrationContext.ChinaOffset)
                .AddHours(-DayBoundaryHour);
            return shifted.ToString("yyyy-MM-dd");
        }
    }
}
