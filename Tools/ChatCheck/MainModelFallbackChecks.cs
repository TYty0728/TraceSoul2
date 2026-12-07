using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TraceSoul2.Data;
using TraceSoul2.Host;
using TraceSoul2.Logic;
using TraceSoul2.Manager;
using TraceSoul2.Plugins;
using TraceSoul2.Plugins.Builtin;
using TraceSoul2.Prompts;

internal static partial class Program
{
    private const string FallbackOk = "{\"choices\":[{\"message\":{\"content\":\"{\\\"step\\\":\\\"finish\\\",\\\"reply\\\":\\\"ok\\\"}\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":3}}";

    private static async Task RunMainModelFallbackChecksAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "main-fallback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await CheckSharedBackoffAsync(root);
            await CheckFallbackWireAsync(root);
            await CheckGlmJsonWireAsync(root);
            await CheckDeepSeekJsonBoundaryAsync();
            await CheckFallbackClientBoundaryAsync();
            await CheckFallbackKernelAsync();
            CheckFallbackConfiguration(root);
            Require(FailureProtection.SafeReason(new InvalidOperationException("retry exhausted", new TimeoutException())) ==
                "请求超时或任务被中断", "包装后的超时仍给出准确安全原因");
            Require(FailureProtection.SafeReason(new InvalidOperationException("语言模型连续 1 次返回了空 content。request_id=private")) ==
                "模型返回空白正文", "空正文给出明确分类且不泄露供应商诊断");
            foreach (var error in new Exception[] { new MissingFieldException("private"), new MissingMethodException("private"), new TypeLoadException("private") })
                Require(FailureProtection.SafeReason(new InvalidOperationException("wrapped", error)) == "程序组件版本不一致或缺失，请核对 Host 与共享 DLL",
                    "组件装载错误的安全分类穿透包装");
        }
        finally { Directory.Delete(root, true); }
        Console.WriteLine("Main model fallback checks passed: GLM JSON/text wire format and repair, three-stage wire bounds, cancellation, continuity, safe failures and persisted choices.");
    }

    private static async Task CheckDeepSeekJsonBoundaryAsync()
    {
        var messages = new List<DeepSeekMessageData> {
            new DeepSeekMessageData("system", "stable identity"),
            new DeepSeekMessageData("user", "earlier turn"),
            new DeepSeekMessageData("assistant", "earlier plain speech"),
            new DeepSeekMessageData("user", "Return JSON matching the given schema."),
            new DeepSeekMessageData("user", new string('x', 12000)),
            new DeepSeekMessageData("user", "current turn") };
        var before = JsonSerializer.Serialize(messages, new JsonSerializerOptions { IncludeFields = true });
        var expected = JsonDocument.Parse(before);
        var config = new DeepSeekConfigData { BaseUrl = "https://api.deepseek.com", Model = "deepseek-flash",
            Type = "openai_chat_completion", ThinkingEnabled = true, ReasoningEffort = "low", MaxTokens = 8192 };
        foreach (var protocolFormat in new[] { true, false })
        foreach (var thinking in new[] { true, false })
        {
            config.ThinkingEnabled = thinking;
            using var wire = JsonDocument.Parse(DeepSeekClientManager.BuildChatRequestJson(config, messages, 1f, true, protocolFormat));
            var root = wire.RootElement;
            var sent = root.GetProperty("messages");
            Require(sent.GetArrayLength() == messages.Count + 1 &&
                sent[messages.Count].GetProperty("content").GetString() == CorePrompts.Transport.DeepSeekJsonOutput,
                "DeepSeek首次及协议降级JSON请求带明确队尾格式要求，思考开关不影响约束");
            for (var i = 0; i < messages.Count; i++)
                Require(sent[i].GetRawText() == expected.RootElement[i].GetRawText(),
                    "DeepSeek队尾约束保留身份、历史、任务、纠正反馈的原始前缀");
            Require(root.GetProperty("max_tokens").GetInt32() == 8192 &&
                root.GetProperty("thinking").GetProperty("type").GetString() == (thinking ? "enabled" : "disabled"),
                "输出约束不修改思考参数或token上限");
        }
        using (var text = JsonDocument.Parse(DeepSeekClientManager.BuildChatRequestJson(config, messages, 1f, false, false)))
            Require(text.RootElement.GetProperty("messages").GetArrayLength() == messages.Count,
                "DeepSeek普通文字调用不能添加JSON要求");
        var guarded = new List<DeepSeekMessageData>(messages) {
            new DeepSeekMessageData("user", CorePrompts.Transport.DeepSeekJsonOutput) };
        using (var repeated = JsonDocument.Parse(DeepSeekClientManager.BuildChatRequestJson(config, guarded, 1f, true, true)))
            Require(repeated.RootElement.GetProperty("messages").GetArrayLength() == guarded.Count,
                "重复组装不叠加相同格式尾注");
        foreach (var model in new[] { "glm-5.2", "compatible-test", "kimi-k3" })
        {
            config.BaseUrl = model == "kimi-k3" ? "https://api.moonshot.cn/v1" : "https://example.invalid/v1";
            config.Model = model;
            using var other = JsonDocument.Parse(DeepSeekClientManager.BuildChatRequestJson(config, messages, 1f, true, true));
            Require(other.RootElement.GetProperty("messages").GetArrayLength() == messages.Count,
                "其他供应商不接收DeepSeek专用格式尾注");
        }
        Require(before == JsonSerializer.Serialize(messages, new JsonSerializerOptions { IncludeFields = true }),
            "格式约束不写回调用方消息，切备用及后续轮次不污染");
        using var deepseek = new FailureHttpServer(200,
            "{\"choices\":[{\"message\":{\"content\":\"   \"},\"finish_reason\":\"stop\"}]}");
        using var backup = new FailureHttpServer(200, FallbackOk);
        var first = new DeepSeekClientManager(new DeepSeekConfigData { BaseUrl = deepseek.Url, Type = "deepseek",
            Model = "deepseek-flash", ApiKey = "test", EmptyContentRetries = 1 }, singleAttempt: true);
        var second = new DeepSeekClientManager(new DeepSeekConfigData { BaseUrl = backup.Url,
            Model = "compatible-test", ApiKey = "test" }, singleAttempt: true);
        var route = new MainModelFallbackClient(new ILlmClient[] { first, second });
        Require((await route.CompleteJsonAsync(messages)).Contains("ok") && deepseek.Calls == 1 && backup.Calls == 1,
            "DeepSeek补格式后仍空白时仅一次请求后切备用，不增加重试");
        using var primaryRequest = JsonDocument.Parse(deepseek.Requests.Single());
        using var backupRequest = JsonDocument.Parse(backup.Requests.Single());
        Require(primaryRequest.RootElement.GetProperty("messages").GetArrayLength() == messages.Count + 1 &&
            backupRequest.RootElement.GetProperty("messages").GetArrayLength() == messages.Count,
            "实际HTTP仅DeepSeek携带格式尾注，备用沿用原始上下文");
        expected.Dispose();
    }

    private static LlmProviderStore MakeFallbackStore(string path, params (string Id, string Url, string Type)[] providers)
    {
        var store = new LlmProviderStore(path);
        foreach (var p in providers)
            store.Upsert(new LlmProviderRecord { id = p.Id, baseUrl = p.Url, type = p.Type,
                model = p.Id + "-model", apiKey = "test", timeout = 5, transientRetries = 0 });
        store.Select(providers[0].Id, providers[0].Id + "-model");
        store.SetMainFallbacks(new MainModelFallbackSettings {
            secondary = providers.Length > 1 ? new LlmSlotRef { providerId = providers[1].Id, model = providers[1].Id + "-model" } : null,
            tertiary = providers.Length > 2 ? new LlmSlotRef { providerId = providers[2].Id, model = providers[2].Id + "-model" } : null });
        return store;
    }

    private static async Task CheckSharedBackoffAsync(string root)
    {
        var messages = new List<DeepSeekMessageData> { new("user", "synthetic") };
        foreach (var native in new[] { false, true })
        foreach (var review in new[] { false, true })
        {
            var ok = native ? "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"ok\"}]},\"finishReason\":\"STOP\"}]}" : FallbackOk;
            using var primary = new FailureHttpServer(503, "{}", call => (call < 3 ? 503 : 200, call < 3 ? "{}" : ok));
            using var backup = new FailureHttpServer(200, FallbackOk);
            var store = MakeFallbackStore(Path.Combine(root, Guid.NewGuid().ToString("N"), "providers.json"),
                ("primary", primary.Url, native ? LlmProviderCatalog.GoogleGenAi : null), ("backup", backup.Url, null));
            var record = store.Get("primary"); record.transientRetries = 2; store.Upsert(record);
            var client = review ? store.CreateReviewClient() : store.CreateCurrentClient();
            await client.CompleteTextAsync(messages);
            Require(primary.Calls == 3 && backup.Calls == 0 && store.Protection.List().Count == 0,
                "两种协议的主动/聊天路由和复盘共享供应商退避，恢复后不切备用或报告失败");
        }
        using var failed = new FailureHttpServer(429, "{}");
        using var success = new FailureHttpServer(200, FallbackOk);
        var bounded = MakeFallbackStore(Path.Combine(root, "bounded", "providers.json"),
            ("primary", failed.Url, null), ("backup", success.Url, null));
        var config = bounded.Get("primary"); config.transientRetries = 2; bounded.Upsert(config);
        await bounded.CreateCurrentClient().CompleteTextAsync(messages);
        Require(failed.Calls == 3 && success.Calls == 1, "429退避耗尽后仅切换一次备用，单通道最多三次");
    }

    private static async Task CheckGlmJsonWireAsync(string root)
    {
        var messages = new List<DeepSeekMessageData> {
            new DeepSeekMessageData("system", "Return JSON with step and reply."),
            new DeepSeekMessageData("user", "hello") };
        foreach (var fallback in new[] { false, true })
        foreach (var thinking in new[] { false, true })
        {
            using var primary = new FailureHttpServer(200,
                "{\"choices\":[{\"message\":{\"content\":\"   \"},\"finish_reason\":\"stop\"}]}");
            using var glm = new FailureHttpServer(200, FallbackOk, call => (200, call == 1
                ? "{\"choices\":[{\"message\":{\"content\":\"hello, plain text instead of JSON\"},\"finish_reason\":\"stop\"}]}"
                : FallbackOk));
            var store = new LlmProviderStore(Path.Combine(root, "glm-" + fallback + "-" + thinking, "providers.json"));
            store.Upsert(new LlmProviderRecord { id = "glm", baseUrl = glm.Url, model = "glm-5.2",
                apiKey = "test", timeout = 5, thinkingEnabled = thinking, reasoningEffort = "low" });
            if (fallback)
            {
                store.Upsert(new LlmProviderRecord { id = "primary", baseUrl = primary.Url,
                    model = "deepseek-flash", type = "deepseek", apiKey = "test", timeout = 5 });
                store.Select("primary", "deepseek-flash");
                store.SetMainFallbacks(new MainModelFallbackSettings {
                    secondary = new LlmSlotRef { providerId = "glm", model = "glm-5.2" } });
            }
            else store.Select("glm", "glm-5.2");
            var client = store.CreateCurrentClient();
            var result = await DeepSeekStructuredOutputLogic.CompleteAsync<AgentOutputData>(client, messages,
                x => x.step == "finish" && x.reply == "ok", "输出缺少有效字段", default);
            Require(result.reply == "ok" && glm.Calls == 2 && primary.Calls == (fallback ? 1 : 0),
                "GLM主用/备用格式错误只在当前GLM纠正一次，不重放失败的主通道");
            foreach (var body in glm.Requests)
            {
                using var request = JsonDocument.Parse(body);
                var value = request.RootElement;
                Require(value.GetProperty("response_format").GetProperty("type").GetString() == "json_object",
                    "GLM首次与纠正请求都必须传递JSON模式");
                Require(value.GetProperty("thinking").GetProperty("type").GetString() == (thinking ? "enabled" : "disabled") &&
                    value.GetProperty("reasoning_effort").GetString() == (thinking ? "low" : "none"),
                    "GLM JSON模式保留原思考开关和强度");
            }
            using var original = JsonDocument.Parse(glm.Requests[0]);
            using var repaired = JsonDocument.Parse(glm.Requests[1]);
            Require(original.RootElement.GetProperty("messages").GetArrayLength() == messages.Count &&
                repaired.RootElement.GetProperty("messages").GetArrayLength() == messages.Count + (fallback ? 2 : 1) &&
                store.Protection.List().Count == 0,
                "GLM格式纠正保留原消息并追加反馈，主用内部纠正/备用外层纠正成功不产生持久失败报告");
            await client.CompleteTextAsync(messages);
            using var textRequest = JsonDocument.Parse(glm.Requests.Last());
            Require(!textRequest.RootElement.TryGetProperty("response_format", out _),
                "GLM普通文本请求不能携带JSON模式或null占位");
        }
        // The existing protocol-compatibility retry must still be able to remove response_format.
        var config = new DeepSeekConfigData { Model = "glm-5.2", BaseUrl = "http://127.0.0.1:1", ApiKey = "test" };
        using var relaxed = JsonDocument.Parse(DeepSeekClientManager.BuildChatRequestJson(config, messages, 1f, true, false));
        Require(!relaxed.RootElement.TryGetProperty("response_format", out _), "GLM兼容重试允许省略JSON模式字段");
        config.Type = "deepseek";
        config.Model = "deepseek-flash";
        using var deepseekText = JsonDocument.Parse(DeepSeekClientManager.BuildChatRequestJson(config, messages, 1f, false, false));
        Require(!deepseekText.RootElement.TryGetProperty("response_format", out _),
            "共用请求DTO不能向DeepSeek普通文本请求新增JSON模式字段");
    }

    private static async Task CheckFallbackWireAsync(string root)
    {
        var messages = new List<DeepSeekMessageData> { new DeepSeekMessageData("system", "same identity"),
            new DeepSeekMessageData("user", "same private turn") };
        foreach (var exhausted in new[] { false, true })
        {
            const string refusal = "{\"choices\":[{\"message\":{\"content\":\"\",\"refusal\":\"declined\"},\"finish_reason\":\"content_filter\"}]}";
            using var primary = new FailureHttpServer(200, refusal);
            using var secondary = new FailureHttpServer(200,
                "{\"promptFeedback\":{\"blockReason\":\"SAFETY\"}}");
            using var tertiary = new FailureHttpServer(200, exhausted ? refusal : FallbackOk);
            var store = MakeFallbackStore(Path.Combine(root, "refusal-" + exhausted, "providers.json"),
                ("primary", primary.Url, null), ("secondary", secondary.Url, LlmProviderCatalog.GoogleGenAi),
                ("tertiary", tertiary.Url, null));
            var client = store.CreateCurrentClient();
            if (exhausted)
            {
                try { await client.CompleteJsonAsync(messages); throw new Exception("Expected exhausted route"); }
                catch (MainModelFallbackException) { }
                await ExpectFailureAsync(() => client.CompleteJsonAsync(messages));
            }
            else Require((await client.CompleteJsonAsync(messages)).Contains("ok"), "两种协议内容审核拒绝后三级成功");
            Require(primary.Calls == 1 && secondary.Calls == 1 && tertiary.Calls == 1 &&
                store.Protection.List().Count == (exhausted ? 1 : 0),
                "审核拒绝每级一次，成功不报故障，全部失败统一报告且不重开请求");
            using var primaryRequest = JsonDocument.Parse(primary.Requests.Single());
            using var secondaryRequest = JsonDocument.Parse(secondary.Requests.Single());
            using var tertiaryRequest = JsonDocument.Parse(tertiary.Requests.Single());
            Require(!primaryRequest.RootElement.TryGetProperty("max_tokens", out _) &&
                !secondaryRequest.RootElement.GetProperty("generationConfig").TryGetProperty("maxOutputTokens", out _) &&
                !tertiaryRequest.RootElement.TryGetProperty("max_tokens", out _),
                "聊天主模型与两级备用均使用各自上游的输出上限");
        }
        foreach (var firstStatus in new[] { 500, 429, 400, 401, 402, 403, 404, 408, 422, 200 })
        {
            using var first = new FailureHttpServer(firstStatus, firstStatus == 200
                ? "{\"choices\":[{\"message\":{\"content\":\"\"},\"finish_reason\":\"stop\"}]}"
                : "{\"error\":{\"message\":\"private upstream secret-key\"}}");
            using var second = new FailureHttpServer(503, "{\"error\":{\"message\":\"unavailable\"}}");
            using var third = new FailureHttpServer(200, FallbackOk);
            var store = MakeFallbackStore(Path.Combine(root, "wire-" + firstStatus, "providers.json"),
                ("primary", first.Url, null), ("secondary", second.Url, null), ("tertiary", third.Url, null));
            var logs = new List<string>();
            var client = store.CreateCurrentClient(logs.Add);
            var result = await client.CompleteJsonAsync(messages, promptCacheKey: "same-cache");
            Require(result.Contains("ok") && first.Calls == 1 && second.Calls == 1 && third.Calls == 1,
                "每级一次 HTTP 请求且按序转三级：" + firstStatus);
            Require(client.ProviderId == "tertiary" && client.Model == "tertiary-model" &&
                ((ILlmEndpoint)client).BaseUrl == third.Url && ((ILlmUsageReporter)client).LastUsage != null,
                "实际供应商、模型、地址和用量跟随成功通道");
            var reports = store.Protection.List();
            Require(reports.Count == (firstStatus == 200 ? 1 : 2) && reports.All(x => x.NonBlocking &&
                    !x.Reason.Contains("secret-key") && !x.Reason.Contains("private upstream")) &&
                reports.Any(x => x.Reason.Contains("unavailable")) &&
                logs.Count(x => x.Contains("主模型切换")) == 2 &&
                logs.All(x => !x.Contains("secret-key") && !x.Contains("private upstream")),
                "备用成功后仍保留失败通道的 error 供 QQ 通知，切换日志不含密钥或上游私密正文：" + firstStatus);
            var bodies = new[] { first.Requests.Single(), second.Requests.Single(), third.Requests.Single() }
                .Select(x => JsonDocument.Parse(x).RootElement.GetProperty("messages").GetRawText()).ToList();
            Require(bodies.Distinct().Count() == 1, "三通道使用完全相同的身份和本轮消息，不复制新主体");
            await client.CompleteTextAsync(messages);
            Require(first.Calls == 1 && second.Calls == 1 && third.Calls == 2, "本轮后续表达沿用已成功通道，不重新碰失败通道");
            await store.CreateCurrentClient().CompleteJsonAsync(messages);
            Require(first.Calls == 2 && second.Calls == 2 && third.Calls == 3, "新轮次重新从主模型开始");
            Require(store.CurrentId == "primary", "临时切换不改用户保存的主模型");
        }
        using (var primary = new FailureHttpServer(200, FallbackOk))
        using (var second = new FailureHttpServer(500, "{}"))
        {
            var store = MakeFallbackStore(Path.Combine(root, "success", "providers.json"),
                ("primary", primary.Url, null), ("secondary", second.Url, null));
            await store.CreateCurrentClient().CompleteJsonAsync(messages);
            Require(primary.Calls == 1 && second.Calls == 0, "主模型成功不触发备用");
        }
        using (var primary = new FailureHttpServer(500, "{}"))
        using (var second = new FailureHttpServer(500, "{}"))
        using (var third = new FailureHttpServer(500, "{}"))
        {
            var store = MakeFallbackStore(Path.Combine(root, "exhausted", "providers.json"),
                ("primary", primary.Url, null), ("secondary", second.Url, null), ("tertiary", third.Url, null));
            var client = store.CreateCurrentClient();
            try { await client.CompleteJsonAsync(messages); throw new Exception("Expected failure"); }
            catch (MainModelFallbackException error)
            { Require(error.Message.Contains("primary") && error.Message.Contains("tertiary"), "最终错误包含各通道安全诊断"); }
            Require(primary.Calls == 1 && second.Calls == 1 && third.Calls == 1 && store.Protection.List().Count == 4,
                "三通道各报告一次请求失败，整轮再汇总一次，不循环");
            await ExpectFailureAsync(() => client.CompleteJsonAsync(messages));
            Require(primary.Calls + second.Calls + third.Calls == 3, "耗尽的本轮客户端不能重新花费");
        }
        foreach (var native in new[] { false, true })
        {
            using var primary = new FailureHttpServer(503, "{}");
            using var second = new FailureHttpServer(200, !native
                ? "{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"ok\"}]},\"finishReason\":\"STOP\"}]}" : FallbackOk);
            var store = MakeFallbackStore(Path.Combine(root, "native-" + native, "providers.json"),
                ("primary", primary.Url, native ? LlmProviderCatalog.GoogleGenAi : null),
                ("secondary", second.Url, native ? null : LlmProviderCatalog.GoogleGenAi));
            await store.CreateCurrentClient().CompleteTextAsync(messages);
            Require(primary.Calls == 1 && second.Calls == 1, "Gemini 原生与兼容协议遵守每级一次");
        }
        using (var quota = new FailureHttpServer(429, "{\"error\":{\"message\":\"You've reached your usage limit for gemini-4-argon. See https://one.google.com/ai?foo=secret\"}}"))
        using (var recovered = new FailureHttpServer(200, FallbackOk))
        {
            var store = MakeFallbackStore(Path.Combine(root, "quota-notice", "providers.json"),
                ("primary", quota.Url, null), ("secondary", recovered.Url, null));
            Require((await store.CreateCurrentClient().CompleteJsonAsync(messages)).Contains("ok"), "额度失败后备用仍完成回复");
            var report = store.Protection.List().Single();
            Require(report.Key.StartsWith("llm:primary:primary-model:429") && report.NonBlocking &&
                report.Label == "语言模型请求失败" && report.Reason.Contains("HTTP 429") &&
                report.Reason.Contains("usage limit for gemini-4-argon") &&
                report.Reason.Contains("https://one.google.com/ai") && !report.Reason.Contains("foo=secret") &&
                !report.Diagnostic.Contains("usage limit"),
                "请求失败的 error 进入 QQ 通知，查询串和诊断原文不进入");
        }
    }

    private static async Task CheckFallbackClientBoundaryAsync()
    {
        var messages = new List<DeepSeekMessageData> { new DeepSeekMessageData("user", "unchanged") };
        var first = new FallbackProbe("first", () => throw new TimeoutException());
        var second = new FallbackProbe("second", () => "ok");
        var route = new MainModelFallbackClient(new[] { first, second });
        Require(await route.CompleteJsonAsync(messages, promptCacheKey: "cache") == "ok" && first.Calls == 1 && second.Calls == 1 &&
            ReferenceEquals(first.Messages, second.Messages) && second.CacheKey == "cache", "超时切换携带同一上下文与缓存键");
        using var cancel = new CancellationTokenSource();
        first = new FallbackProbe("first", () => { cancel.Cancel(); throw new HttpRequestException("cancel race"); });
        second = new FallbackProbe("second", () => "ok");
        route = new MainModelFallbackClient(new[] { first, second });
        try { await route.CompleteJsonAsync(messages, cancel.Token); throw new Exception("Expected cancellation"); }
        catch (OperationCanceledException) { }
        Require(second.Calls == 0, "用户取消，即使表现为网络错误也不切换");
        foreach (var error in new Exception[] { new LlmContentRejectedException(),
            new InvalidOperationException("output schema rejected"), new Exception("unknown failure"),
            new OperationCanceledException("provider timeout"), new MissingMethodException("component mismatch") })
        foreach (var json in new[] { true, false })
        {
            first = new FallbackProbe("first", () => throw error);
            second = new FallbackProbe("second", () => throw new LlmContentRejectedException());
            var third = new FallbackProbe("third", () => "ok");
            route = new MainModelFallbackClient(new[] { first, second, third });
            var result = json ? await route.CompleteJsonAsync(messages, promptCacheKey: "cache")
                : await route.CompleteTextAsync(messages, promptCacheKey: "cache");
            Require(result == "ok" && first.Calls == 1 && second.Calls == 1 && third.Calls == 1 &&
                ReferenceEquals(first.Messages, third.Messages) && third.CacheKey == "cache",
                "模型调用的任意错误及非调用方取消均按序切换，二级拒绝继续三级：" + error.GetType().Name);
        }
        first = new FallbackProbe("first", () => throw new JsonException("private upstream body"));
        second = new FallbackProbe("second", () => "ok");
        Require(await new MainModelFallbackClient(new[] { first, second }).CompleteJsonAsync(messages) == "ok" && second.Calls == 1,
            "供应商外层 HTTP JSON 损坏可切换，生成正文的业务校验仍在外层处理");
    }

    private static void CheckFallbackConfiguration(string root)
    {
        var path = Path.Combine(root, "config", "providers.json");
        var store = new LlmProviderStore(path);
        Require(string.IsNullOrEmpty(store.MainFallbacks().secondary.providerId), "旧配置默认无备用");
        foreach (var id in new[] { "primary", "secondary", "tertiary" })
            store.Upsert(new LlmProviderRecord { id = id, model = id, apiKey = "test", baseUrl = "http://127.0.0.1:1/" + id });
        store.Select("primary", "primary");
        var settings = new MainModelFallbackSettings {
            secondary = new LlmSlotRef { providerId = "secondary", model = "secondary" },
            tertiary = new LlmSlotRef { providerId = "tertiary", model = "tertiary" } };
        store.SetMainFallbacks(settings);
        store = new LlmProviderStore(path);
        Require(store.MainFallbacks().secondary.providerId == "secondary" && store.MainFallbacks().tertiary.providerId == "tertiary",
            "保存和重启保留顺序");
        var before = File.ReadAllText(path);
        foreach (var bad in new[] {
            new LlmSlotRef { providerId = "primary", model = "primary" },
            new LlmSlotRef { providerId = "tertiary", model = "tertiary" },
            new LlmSlotRef { providerId = "missing", model = "missing" } })
        {
            try { store.SetMainFallbacks(new MainModelFallbackSettings { secondary = bad, tertiary = settings.tertiary }); throw new Exception("Expected rejection"); }
            catch (ArgumentException) { }
            Require(File.ReadAllText(path) == before, "无效或重复选择原子拒绝，不部分保存");
        }
        try { store.Select("secondary", "secondary"); throw new Exception("Expected duplicate rejection"); }
        catch (ArgumentException) { }
        Require(store.CurrentId == "primary", "修改主模型也检查重复通道");
        store.UpsertModel("secondary", "secondary", false, null);
        var logs = new List<string>();
        store.CreateCurrentClient(logs.Add);
        Require(logs.Any(x => x.Contains("secondary")), "已停用备用不能被调用");
        store.Delete("secondary");
        Require(string.IsNullOrEmpty(store.MainFallbacks().secondary.providerId), "删除供应商清理其备用引用");
        store.DeleteModel("tertiary", "tertiary");
        Require(string.IsNullOrEmpty(store.MainFallbacks().tertiary.providerId), "删除模型清理其备用引用");
        store.SetMainFallbacks(new MainModelFallbackSettings());
        Require(string.IsNullOrEmpty(new LlmProviderStore(path).MainFallbacks().tertiary.providerId), "清空配置关闭备用并持久化");
    }

    private static async Task CheckFallbackKernelAsync()
    {
        using var store = new SqliteMemoryManager(":memory:");
        store.SavePairIdentity("测试者", "同伴", "测试者");
        var services = new TracePluginServices(store, new HierarchicalVectorRouterLogic(new FakeEncoder()));
        using var manager = new TracePluginManager(store, services);
        manager.RegisterExternal(new DialogueTracePlugin());
        manager.RegisterExternal(new InnerLifePlugin());
        var probe = new AgentProbePlugin();
        manager.RegisterExternal(probe);
        var sequence = new Queue<string>(new[] {
            "{\"step\":\"continue\",\"actions\":[{\"call_id\":\"only-once\",\"capability_id\":\"check.agent.read\",\"arguments\":[{\"name\":\"query\",\"value\":\"test\"}]}]}" });
        var first = new FallbackProbe("first", () => sequence.Count > 0 ? sequence.Dequeue() : throw new TimeoutException());
        var second = new FallbackProbe("second", () => "{\"step\":\"finish\",\"reply\":\"完成。\",\"inner\":\"同一份内心\"}");
        await new KernelLogic(store, new MainModelFallbackClient(new[] { first, second }), manager)
            .ChatAsync("fallback-one-soul", "查一次资料");
        var moments = store.GetRecentMoments("fallback-one-soul", 30);
        Require(probe.Count == 1 && moments.Count(m => m.Content == "查一次资料") == 1 &&
            moments.Count(m => m.Content == "完成。") == 1, "执行工具后推理超时只切模型，工具、入站及回复均不重复");
        Require(store.LoadOrCreateInnerRuntime("fallback-one-soul").Narrative == "同一份内心", "备用写回同一人格runtime");
        Require(second.Messages.Any(m => m.content != null && m.content.Contains("答案42")), "备用接续原工具回执");
    }

    private sealed class FallbackProbe : ILlmClient
    {
        private readonly Func<string> call;
        public string ProviderId { get; }
        public string Model => ProviderId;
        public int Calls;
        public List<DeepSeekMessageData> Messages;
        public string CacheKey;
        public FallbackProbe(string id, Func<string> call) { ProviderId = id; this.call = call; }
        public Task<string> CompleteJsonAsync(List<DeepSeekMessageData> messages, CancellationToken token = default, string promptCacheKey = null)
        { Calls++; Messages = messages; CacheKey = promptCacheKey; return Task.FromResult(call()); }
        public Task<string> CompleteTextAsync(List<DeepSeekMessageData> messages, CancellationToken token = default, string promptCacheKey = null)
            => CompleteJsonAsync(messages, token, promptCacheKey);
        public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken token = default)
            => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
    }
}
