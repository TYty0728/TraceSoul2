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
                    Require(!value.TryGetProperty("max_tokens", out _), "GLM复盘省略输出上限");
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
                var legacy = store.Get("probe");
                legacy.maxTokens = 4096;
                store.Upsert(legacy);
                store = new LlmProviderStore(path);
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
                    Require(!config.ThinkingEnabled && config.TimeoutSeconds == 600 && config.Temperature == store.ReviewTemperature &&
                        config.OmitOutputTokenLimit,
                        "复盘测试沿用关思考、复盘温度与超时");
                }
                if (status == 200)
                {
                    await store.CreateJudgmentClient().CompleteTextAsync(messages);
                    using var ordinary = JsonDocument.Parse(server.Requests[0]);
                    using var judgment = JsonDocument.Parse(server.Requests[1]);
                    foreach (var request in new[] { ordinary, judgment })
                    {
                        var generation = native ? request.RootElement.GetProperty("generationConfig") : request.RootElement;
                        Require(!generation.TryGetProperty(native ? "maxOutputTokens" : "max_tokens", out _),
                            "两种协议的普通测试与判断请求都省略旧供应商的输出上限");
                    }
                }
            }
            foreach (var (model, url, field) in new[]
            {
                ("deepseek-flash", "https://api.deepseek.com/v1", "max_tokens"),
                ("glm-5.3-flash", "https://open.bigmodel.cn/api/paas/v4", "max_tokens"),
                ("kimi-k3", "https://api.moonshot.cn/v1", "max_completion_tokens"),
                ("gpt-6.1-sol", "https://example.invalid/v1", "max_completion_tokens")
            })
            foreach (var json in new[] { false, true })
            {
                var config = new DeepSeekConfigData { Model = model, BaseUrl = url, MaxTokens = 4096 };
                var messages = new List<DeepSeekMessageData> { new("user", "Reply OK") };
                using var ordinary = JsonDocument.Parse(DeepSeekClientManager.BuildChatRequestJson(config, messages, 0.2f, json, json));
                config.OmitOutputTokenLimit = true;
                using var review = JsonDocument.Parse(DeepSeekClientManager.BuildChatRequestJson(config, messages, 0.2f, json, json));
                Require(ordinary.RootElement.GetProperty(field).GetInt32() == 4096 &&
                    !review.RootElement.TryGetProperty(field, out _), model + " 按调用配置发送或省略输出上限");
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
                    !chore.RootElement.TryGetProperty("max_tokens", out _),
                    "整理槽留空时用当前主模型，温度 0.1，省略输出上限");
                Require(review.RootElement.GetProperty("model").GetString() == "review-model" &&
                    review.RootElement.GetProperty("temperature").GetSingle() == 0.2f,
                    "复盘槽保持自己的模型和复盘温度");
            }
            await store.CreateJudgmentClient().CompleteJsonAsync(messages);
            using (var judgment = JsonDocument.Parse(server.Requests[2]))
                Require(judgment.RootElement.GetProperty("model").GetString() == "chat-model" &&
                    judgment.RootElement.GetProperty("temperature").GetSingle() == 0.2f &&
                    !judgment.RootElement.TryGetProperty("max_tokens", out _),
                    "筛选、排序和身份卡使用当前主模型与复盘温度，省略输出上限");
            store.SetSlot(LlmSlotNames.Maintenance, "default", "chore-model");
            await store.CreateMaintenanceClient().CompleteJsonAsync(messages);
            await store.CreateOrganizerClient().CompleteJsonAsync(messages);
            using (var chosen = JsonDocument.Parse(server.Requests[3]))
            using (var organizer = JsonDocument.Parse(server.Requests[4]))
            {
                Require(chosen.RootElement.GetProperty("model").GetString() == "chore-model" &&
                    chosen.RootElement.GetProperty("temperature").GetSingle() == 0.1f &&
                    !chosen.RootElement.TryGetProperty("max_tokens", out _),
                    "短整理使用指定模型，温度 0.1，省略输出上限");
                Require(organizer.RootElement.GetProperty("model").GetString() == "chore-model" &&
                    organizer.RootElement.GetProperty("temperature").GetSingle() == 0.1f &&
                    !organizer.RootElement.TryGetProperty("max_tokens", out _),
                    "日终总结使用整理槽，温度 0.1，省略输出上限");
            }
            await store.CreateCurrentClient().CompleteJsonAsync(messages);
            using (var chat = JsonDocument.Parse(server.Requests[5]))
                Require(!chat.RootElement.TryGetProperty("max_tokens", out _), "聊天请求由上游决定输出上限");
            var probe = (DeepSeekClientManager)store.CreateTestClient("default", "chore-model", LlmSlotNames.Maintenance);
            Require(!probe.ConfigSnapshot.ThinkingEnabled && probe.ConfigSnapshot.Temperature == 0.1f &&
                probe.ConfigSnapshot.OmitOutputTokenLimit && probe.ConfigSnapshot.TimeoutSeconds != 600,
                "整理槽测试沿用关思考、0.1 和普通超时，省略输出上限");
            var longForm = (DeepSeekClientManager)store.CreateTestClient("default", "chore-model", "organize");
            Require(!longForm.ConfigSnapshot.ThinkingEnabled && longForm.ConfigSnapshot.Temperature == 0.1f &&
                longForm.ConfigSnapshot.OmitOutputTokenLimit && longForm.ConfigSnapshot.TimeoutSeconds == 600,
                "日终总结关闭思考，温度 0.1，超时 600 秒，省略输出上限");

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

            var moved = new LlmProviderStore(Path.Combine(root, "review-organizer.json"));
            moved.Upsert(new LlmProviderRecord { id = "Kept", model = "small-model", apiKey = "test", baseUrl = server.Url });
            moved.SetSlot(LlmSlotNames.Review, "Kept", "night-model");
            Require(moved.AdoptReviewOrganizer() &&
                moved.Slots()[LlmSlotNames.Maintenance].providerId == "Kept" &&
                moved.Slots()[LlmSlotNames.Maintenance].model == "night-model" &&
                string.IsNullOrEmpty(moved.Slots()[LlmSlotNames.Review].providerId),
                "整理槽为空时，旧复盘模型迁入整理槽并清空复盘槽");
            moved.SetSlot(LlmSlotNames.Review, "Kept", "night-model");
            Require(!moved.AdoptReviewOrganizer() &&
                string.IsNullOrEmpty(moved.Slots()[LlmSlotNames.Review].providerId) == false &&
                moved.Slots()[LlmSlotNames.Maintenance].model == "night-model",
                "已经迁过的复盘槽不再写回整理槽");
            var kept = new LlmProviderStore(Path.Combine(root, "review-kept.json"));
            kept.Upsert(new LlmProviderRecord { id = "Kept", model = "small-model", apiKey = "test", baseUrl = server.Url });
            kept.SetSlot(LlmSlotNames.Maintenance, "Kept", "chore-model");
            kept.SetSlot(LlmSlotNames.Review, "Kept", "night-model");
            Require(kept.AdoptReviewOrganizer() &&
                kept.Slots()[LlmSlotNames.Maintenance].model == "chore-model" &&
                string.IsNullOrEmpty(kept.Slots()[LlmSlotNames.Review].providerId),
                "整理槽已有模型时不改它，只清空旧复盘槽");
        }
        finally { Directory.Delete(root, true); }
        Console.WriteLine("Maintenance slot checks passed: empty fallback, explicit model, judgment follows chat, long summary and one-time imports.");
    }
}
