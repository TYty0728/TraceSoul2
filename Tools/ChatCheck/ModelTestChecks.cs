using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using TraceSoul2.Data;
using TraceSoul2.Host;
using TraceSoul2.Manager;

internal static partial class Program
{
    private static async Task RunModelTestChecksAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "model-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            foreach (var model in new[] { "glm-5.3", "glm-5.3-flash", "GLM-5.3-FLASH" })
            {
                using var server = new FailureHttpServer(200, FallbackOk);
                var path = Path.Combine(root, Guid.NewGuid().ToString("N"), "providers.json");
                var store = new LlmProviderStore(path);
                store.Upsert(new LlmProviderRecord { id = "glm", baseUrl = server.Url, model = model,
                    apiKey = "test", timeout = 5, thinkingEnabled = true, reasoningEffort = "max" });
                store.Select("glm", model);
                var before = File.ReadAllText(path);
                var messages = new List<DeepSeekMessageData> { new("user", "Return JSON") };
                foreach (var client in new[] { store.CreateReviewClient(), store.CreateReviewAttemptClient(),
                    store.CreateTestClient("glm", model, "review") })
                    await client.CompleteJsonAsync(messages);
                Require(server.Calls == 3, "GLM复盘、日构建与测试各发一次请求");
                foreach (var body in server.Requests)
                {
                    using var request = JsonDocument.Parse(body);
                    var value = request.RootElement;
                    Require(value.GetProperty("thinking").GetProperty("type").GetString() == "enabled" &&
                        value.GetProperty("reasoning_effort").GetString() == "low",
                        "GLM 5.3复盘关思考偏好必须映射为enabled/low");
                    Require(value.GetProperty("response_format").GetProperty("type").GetString() == "json_object" &&
                        value.GetProperty("temperature").GetSingle() == store.ReviewTemperature,
                        "兼容思考参数保留复盘JSON模式和温度");
                }
                Require(File.ReadAllText(path) == before && store.Protection.List().Count == 0,
                    "GLM兼容不得修改保存的配置或触发保护");
                foreach (var effort in new[] { "low", "high", "max" })
                {
                    var config = new DeepSeekConfigData { Model = model, ThinkingEnabled = true, ReasoningEffort = effort };
                    using var text = JsonDocument.Parse(DeepSeekClientManager.BuildChatRequestJson(config, messages, 1f, false, false));
                    Require(text.RootElement.GetProperty("reasoning_effort").GetString() == effort &&
                        !text.RootElement.TryGetProperty("response_format", out _), "GLM 5.3聊天保留合法思考强度及文本模式");
                }
            }
            foreach (var native in new[] { false, true })
            foreach (var status in new[] { 200, 503 })
            {
                using var server = new FailureHttpServer(status, native
                    ? "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"OK\"}]},\"finishReason\":\"STOP\"}]}"
                    : "{\"choices\":[{\"message\":{\"content\":\"OK\"},\"finish_reason\":\"stop\"}]}");
                var path = Path.Combine(root, native + "-" + status, "providers.json");
                var store = MakeFallbackStore(path, ("probe", server.Url, native ? LlmProviderCatalog.GoogleGenAi : null));
                var before = File.ReadAllText(path);
                var client = store.CreateTestClient("probe", "probe-model");
                var messages = new List<DeepSeekMessageData> { new("user", "Reply OK") };
                if (status == 200) Require(await client.CompleteTextAsync(messages) == "OK", "测试支持兼容及原生协议");
                else await ExpectFailureAsync(() => client.CompleteTextAsync(messages));
                Require(server.Calls == 1, "测试仅调用一次，不重试或走备用");
                Require(store.Protection.List().Count == 0, "测试失败不写入生产错误保护");
                Require(File.ReadAllText(path) == before, "测试不修改模型选择或供应商配置");
                try { store.CreateTestClient("probe", "missing"); throw new Exception("Expected rejection"); }
                catch (ArgumentException) { }
                if (!native)
                {
                    var config = ((DeepSeekClientManager)store.CreateTestClient("probe", "probe-model", "review")).ConfigSnapshot;
                    Require(!config.ThinkingEnabled && config.TimeoutSeconds == 600 && config.Temperature == store.ReviewTemperature,
                        "复盘测试沿用关思考、复盘温度与超时");
                }
            }
        }
        finally { Directory.Delete(root, true); }
        await RunMaintenanceSlotChecksAsync();
        Console.WriteLine("Model test checks passed: both protocols, success/failure, single request, configuration and protection isolation.");
    }

    private static async Task RunMaintenanceSlotChecksAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "maintenance-slot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var server = new FailureHttpServer(200, FallbackOk);
            var path = Path.Combine(root, "providers.json");
            var store = new LlmProviderStore(path);
            store.Upsert(new LlmProviderRecord { id = "default", baseUrl = server.Url, model = "chat-model",
                apiKey = "test", temperature = 1.6f, maxTokens = 8192, thinkingEnabled = true, reasoningEffort = "high" });
            store.SetSlot(LlmSlotNames.Review, "default", "review-model");
            store.SetReviewTemperature(0.2f);
            var messages = new List<DeepSeekMessageData> { new("user", "Return JSON") };
            await store.CreateMaintenanceClient().CompleteJsonAsync(messages);
            await store.CreateReviewClient().CompleteJsonAsync(messages);
            using (var chore = JsonDocument.Parse(server.Requests[0]))
            using (var review = JsonDocument.Parse(server.Requests[1]))
            {
                Require(chore.RootElement.GetProperty("model").GetString() == "chat-model" &&
                    chore.RootElement.GetProperty("temperature").GetSingle() == 0.1f &&
                    chore.RootElement.GetProperty("max_tokens").GetInt32() == 4096,
                    "整理槽留空时用当前主模型，温度 0.1，不继承聊天高温和长输出上限");
                Require(review.RootElement.GetProperty("model").GetString() == "review-model" &&
                    review.RootElement.GetProperty("temperature").GetSingle() == 0.2f,
                    "复盘槽保持自己的模型和复盘温度");
            }
            store.SetSlot(LlmSlotNames.Maintenance, "default", "chore-model");
            await store.CreateMaintenanceClient().CompleteJsonAsync(messages);
            using (var chosen = JsonDocument.Parse(server.Requests[2]))
                Require(chosen.RootElement.GetProperty("model").GetString() == "chore-model" &&
                    chosen.RootElement.GetProperty("temperature").GetSingle() == 0.1f,
                    "整理槽指定模型后不再跟着主模型，温度仍是 0.1");
            var probe = (DeepSeekClientManager)store.CreateTestClient("default", "chore-model", LlmSlotNames.Maintenance);
            Require(!probe.ConfigSnapshot.ThinkingEnabled && probe.ConfigSnapshot.Temperature == 0.1f &&
                probe.ConfigSnapshot.MaxTokens == 4096 && probe.ConfigSnapshot.TimeoutSeconds != 600,
                "整理槽测试沿用关思考、0.1 和普通超时");

            var imported = new LlmProviderStore(Path.Combine(root, "imported.json"));
            imported.Upsert(new LlmProviderRecord { id = "Kept", model = "small-model", apiKey = "test", baseUrl = server.Url });
            Require(imported.AdoptLegacyNerveProvider("kept") &&
                imported.Slots()[LlmSlotNames.Maintenance].providerId == "Kept" &&
                imported.Slots()[LlmSlotNames.Maintenance].model == "small-model",
                "记忆页旧的子代理提供商迁入整理槽，并保留该供应商当前模型");
            imported.SetSlot(LlmSlotNames.Maintenance, "", "");
            Require(!imported.AdoptLegacyNerveProvider("kept") &&
                string.IsNullOrEmpty(imported.Slots()[LlmSlotNames.Maintenance].providerId),
                "整理槽清空后不再从旧子代理设置写回");
        }
        finally { Directory.Delete(root, true); }
        Console.WriteLine("Maintenance slot checks passed: empty fallback, explicit model, review isolation and one-time nerve import.");
    }
}
