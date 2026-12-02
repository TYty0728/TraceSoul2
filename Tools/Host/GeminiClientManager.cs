using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TraceSoul2.Data;
using TraceSoul2.Logic;
using TraceSoul2.Manager;
using TraceSoul2.Prompts;

namespace TraceSoul2.Host
{
    /// <summary>
    /// Google Gemini 原生 generateContent 口。请求形状抄 AstrBot <c>gemini_source.py</c>：
    /// system_instruction + contents(user/model) + generationConfig + safetySettings。
    /// 陪伴场景默认 BLOCK_NONE；撞到 RECITATION 时按 AstrBot 把温度 +0.2 重试。
    /// </summary>
    public sealed class GeminiClientManager : ILlmClient, ILlmUsageReporter, ILlmEndpoint
    {
        private static readonly HttpClient Http = new HttpClient
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        private readonly DeepSeekConfigData config;
        private readonly bool singleAttempt;
        private readonly bool retryTransientFailures;
        private LlmUsageData lastUsage;

        private static readonly string LlmDumpDir =
            Environment.GetEnvironmentVariable("TRACESOUL2_LLM_DUMP_DIR");
        private static int llmDumpCounter;

        public string ProviderId
        {
            get { return string.IsNullOrWhiteSpace(config.ProviderId) ? "google_gemini" : config.ProviderId; }
        }

        public string Model { get { return config.Model; } }

        public string BaseUrl { get { return config.BaseUrl; } }

        public LlmUsageData LastUsage { get { return lastUsage; } }

        public GeminiClientManager(DeepSeekConfigData config) : this(config, false) { }

        public GeminiClientManager(DeepSeekConfigData config, bool singleAttempt)
            : this(config, singleAttempt, false) { }

        // Allow transport backoff without enabling empty-content/semantic retries.
        public GeminiClientManager(DeepSeekConfigData config, bool singleAttempt, bool retryTransientFailures)
        {
            this.singleAttempt = singleAttempt;
            this.retryTransientFailures = retryTransientFailures;
            this.config = config ?? throw new ArgumentNullException("config");
            if (string.IsNullOrWhiteSpace(this.config.BaseUrl))
                this.config.BaseUrl = "https://generativelanguage.googleapis.com/";
            if (string.IsNullOrWhiteSpace(this.config.Model))
                this.config.Model = "gemini-2.5-flash";
            this.config.Temperature = Math.Max(0f, Math.Min(2f, this.config.Temperature));
            this.config.TopP = Math.Max(0.01f, Math.Min(1f, this.config.TopP));
            this.config.MaxTokens = Math.Max(128, Math.Min(384000, this.config.MaxTokens));
            this.config.TimeoutSeconds = Math.Max(5, Math.Min(600, this.config.TimeoutSeconds));
            this.config.EmptyContentRetries = Math.Max(0, Math.Min(3, this.config.EmptyContentRetries));
            this.config.TransientErrorRetries = Math.Max(0, Math.Min(6, this.config.TransientErrorRetries));
        }

        public async Task<IReadOnlyList<string>> ListModelsAsync(
            CancellationToken cancellationToken = default(CancellationToken))
        {
            RequireKey();
            var url = GeminiRoot(config.BaseUrl) + "/models?key=" + Uri.EscapeDataString(config.ApiKey);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var seenPages = new HashSet<string>(StringComparer.Ordinal);
            var pageToken = string.Empty;
            do
            {
                using (var request = new HttpRequestMessage(HttpMethod.Get, url +
                    (pageToken.Length == 0 ? "" : "&pageToken=" + Uri.EscapeDataString(pageToken))))
                using (var response = await SendWithTimeoutAsync(request, cancellationToken))
                {
                    var body = await response.Content.ReadAsStringAsync();
                    if (!response.IsSuccessStatusCode)
                        throw new InvalidOperationException(
                            "获取 Gemini 模型列表失败 HTTP " + (int)response.StatusCode + "。");
                    foreach (var id in ParseModelIds(body)) ids.Add(id);
                    using var document = JsonDocument.Parse(body);
                    pageToken = document.RootElement.TryGetProperty("nextPageToken", out var next)
                        ? next.GetString() ?? string.Empty : string.Empty;
                    if (pageToken.Length > 0 && (!seenPages.Add(pageToken) || seenPages.Count > 100))
                        throw new InvalidOperationException("Gemini 模型分页异常，已保留原模型。");
                }
            } while (pageToken.Length > 0);
            return ids.OrderBy(x => x, StringComparer.Ordinal).ToList();
        }

        public Task<string> CompleteJsonAsync(
            List<DeepSeekMessageData> messages,
            CancellationToken cancellationToken = default(CancellationToken),
            string promptCacheKey = null)
        {
            return CompleteCoreAsync(messages, true, cancellationToken);
        }

        public Task<string> CompleteTextAsync(
            List<DeepSeekMessageData> messages,
            CancellationToken cancellationToken = default(CancellationToken),
            string promptCacheKey = null)
        {
            return CompleteCoreAsync(messages, false, cancellationToken);
        }

        private async Task<string> CompleteCoreAsync(
            List<DeepSeekMessageData> messages,
            bool json,
            CancellationToken cancellationToken)
        {
            RequireKey();
            var diagnostics = new List<string>();
            var attempts = singleAttempt ? 1 : 1 + config.EmptyContentRetries;
            var temperature = config.Temperature;
            var recitationTries = 0;
            var current = messages;
            var totalRequests = 0;
            for (var attempt = 0; attempt < attempts; )
            {
                GeminiAttempt result;
                var transientRetry = 0;
                while (true)
                {
                    try
                    {
                        if (++totalRequests > 3)
                            throw new InvalidOperationException("模型单次调用已达到 3 次请求上限。");
                        result = await SendOnceAsync(current, temperature, json, cancellationToken);
                        break;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception exception) when (
                        (!singleAttempt || retryTransientFailures) && totalRequests < 3 && transientRetry < Math.Min(2, config.TransientErrorRetries) &&
                        DeepSeekClientManager.IsRetryableProviderException(exception))
                    {
                        transientRetry++;
                        var delayMs = DeepSeekClientManager.ResolveTransientRetryDelayMilliseconds(
                            exception, transientRetry);
                        await Task.Delay(delayMs, cancellationToken);
                    }
                    catch (Exception exception) when (
                        transientRetry > 0 &&
                        DeepSeekClientManager.IsRetryableProviderException(exception))
                    {
                        throw new InvalidOperationException(
                            exception.Message + "（已按退避策略重试 " + transientRetry + " 次）", exception);
                    }
                }
                if (string.Equals(result.FinishReason, "RECITATION", StringComparison.OrdinalIgnoreCase))
                {
                    if (singleAttempt) throw new InvalidOperationException("Gemini 返回 RECITATION，已停止本次请求。");
                    recitationTries++;
                    if (temperature >= 2f || recitationTries > 8)
                        throw new InvalidOperationException("Gemini recitation 在提高温度后仍未解除。");
                    temperature = Math.Min(2f, temperature + 0.2f);
                    diagnostics.Add("recitation，温度提到 " + temperature.ToString("0.0"));
                    continue;
                }
                var incomplete = json && DeepSeekStructuredOutputLogic.LooksIncompleteJson(result.Content);
                if (!incomplete && !string.IsNullOrWhiteSpace(result.Content)) return result.Content;
                diagnostics.Add("第" + (attempt + 1) + "次：" + result.Diagnostic);
                if (attempt >= attempts - 1)
                {
                    if (!string.IsNullOrWhiteSpace(result.Content)) return result.Content;
                    break;
                }
                var truncated = incomplete ||
                                DeepSeekStructuredOutputLogic.LooksLikeTruncatedFinish(result.FinishReason);
                current = json
                    ? AppendRetry(messages, truncated
                        ? CorePrompts.Retry.GeminiJsonTruncated
                        : CorePrompts.Retry.GeminiJsonEmpty)
                    : AppendRetry(messages, truncated
                        ? CorePrompts.Retry.TextTruncated
                        : CorePrompts.Retry.TextEmpty);
                attempt++;
            }
            throw new InvalidOperationException(
                "Gemini 连续返回空 content。" + string.Join("；", diagnostics));
        }

        private async Task<GeminiAttempt> SendOnceAsync(
            List<DeepSeekMessageData> messages,
            float temperature,
            bool json,
            CancellationToken cancellationToken)
        {
            var payload = BuildPayload(messages, temperature, json);
            var model = StripModelsPrefix(config.Model);
            var url = GeminiRoot(config.BaseUrl) + "/models/" + Uri.EscapeDataString(model) +
                      ":generateContent?key=" + Uri.EscapeDataString(config.ApiKey);
            using (var request = new HttpRequestMessage(HttpMethod.Post, url))
            {
                request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                using (var response = await SendWithTimeoutAsync(request, cancellationToken))
                {
                    var body = await response.Content.ReadAsStringAsync();
                    lastUsage = LlmUsageLogic.Parse(body);
                    DumpCall(payload, body);
                    LlmContentRejectionLogic.CheckResponse(body);
                    if (!response.IsSuccessStatusCode)
                    {
                        var failure = new InvalidOperationException(
                            "Gemini API " + (int)response.StatusCode + ": " + TrimError(body));
                        if (DeepSeekClientManager.IsRetryableProviderFailure((int)response.StatusCode, body))
                            DeepSeekClientManager.AttachRetryAfter(failure, response);
                        throw failure;
                    }
                    return ParseAttempt(body);
                }
            }
        }

        private async Task<HttpResponseMessage> SendWithTimeoutAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(config.TimeoutSeconds));
                try
                {
                    return await Http.SendAsync(request, timeout.Token);
                }
                catch (OperationCanceledException exception)
                    when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        "Gemini 请求超过 " + config.TimeoutSeconds + " 秒：" +
                        ProviderId + "/" + Model + "。", exception);
                }
            }
        }

        private string BuildPayload(List<DeepSeekMessageData> messages, float temperature, bool json)
        {
            var systems = new List<string>();
            var turns = new List<GeminiTurn>();
            foreach (var item in messages ?? new List<DeepSeekMessageData>())
            {
                var role = (item.role ?? string.Empty).Trim().ToLowerInvariant();
                var text = string.IsNullOrWhiteSpace(item.content) ? " " : item.content;
                if (role == "system")
                {
                    systems.Add(text);
                    continue;
                }
                var geminiRole = role == "assistant" ? "model" : "user";
                if (turns.Count == 0 && geminiRole == "model")
                    turns.Add(new GeminiTurn("user", " "));
                if (turns.Count > 0 && turns[turns.Count - 1].Role == geminiRole)
                    turns[turns.Count - 1].Append(text, item.images);
                else
                    turns.Add(new GeminiTurn(geminiRole, text, item.images));
            }
            if (turns.Count == 0)
                turns.Add(new GeminiTurn("user", " "));
            var contents = turns.Select(x => (object)new
            {
                role = x.Role,
                parts = x.ToParts()
            }).ToList();

            var generation = new Dictionary<string, object>
            {
                { "temperature", temperature },
                { "topP", config.TopP }
            };
            if (!config.OmitOutputTokenLimit) generation["maxOutputTokens"] = config.MaxTokens;
            if (json) generation["responseMimeType"] = "application/json";
            if (config.ThinkingEnabled)
                generation["thinkingConfig"] = new { thinkingBudget = 1024 };

            var body = new Dictionary<string, object>
            {
                { "contents", contents },
                { "generationConfig", generation },
                {
                    "safetySettings", new[]
                    {
                        Safety("HARM_CATEGORY_HARASSMENT"),
                        Safety("HARM_CATEGORY_HATE_SPEECH"),
                        Safety("HARM_CATEGORY_SEXUALLY_EXPLICIT"),
                        Safety("HARM_CATEGORY_DANGEROUS_CONTENT")
                    }
                }
            };
            if (systems.Count > 0)
                body["systemInstruction"] = new { parts = new[] { new { text = string.Join("\n\n", systems) } } };

            return JsonSerializer.Serialize(body);
        }

        private static List<DeepSeekMessageData> AppendRetry(
            IEnumerable<DeepSeekMessageData> source, string instruction)
        {
            var result = new List<DeepSeekMessageData>(source ?? new DeepSeekMessageData[0]);
            result.Add(new DeepSeekMessageData("user", instruction));
            return result;
        }

        private static object Safety(string category)
        {
            return new { category, threshold = "BLOCK_NONE" };
        }

        private static GeminiAttempt ParseAttempt(string body)
        {
            using (var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body))
            {
                var root = doc.RootElement;
                if (!root.TryGetProperty("candidates", out var candidates) ||
                    candidates.ValueKind != JsonValueKind.Array ||
                    candidates.GetArrayLength() == 0)
                    return new GeminiAttempt("", "unknown", "candidates 为空");

                var first = candidates[0];
                var finish = first.TryGetProperty("finishReason", out var fr)
                    ? (fr.GetString() ?? "unknown") : "unknown";
                var text = new StringBuilder();
                if (first.TryGetProperty("content", out var content) &&
                    content.TryGetProperty("parts", out var parts) &&
                    parts.ValueKind == JsonValueKind.Array)
                {
                    foreach (var part in parts.EnumerateArray())
                    {
                        if (part.TryGetProperty("text", out var t))
                            text.Append(t.GetString());
                    }
                }
                LlmContentRejectionLogic.CheckRefusal(text.ToString());
                return new GeminiAttempt(text.ToString(), finish, "finish_reason=" + finish);
            }
        }

        private static List<string> ParseModelIds(string body)
        {
            var ids = new List<string>();
            using (var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body))
            {
                if (!doc.RootElement.TryGetProperty("models", out var models) ||
                    models.ValueKind != JsonValueKind.Array)
                    throw new InvalidOperationException("Gemini 模型列表格式不正确，缺少 models 数组。");
                foreach (var item in models.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("name", out var nameEl))
                        throw new InvalidOperationException("Gemini 模型列表包含无效模型。");
                    var name = StripModelsPrefix(nameEl.GetString());
                    if (string.IsNullOrWhiteSpace(name))
                        throw new InvalidOperationException("Gemini 模型列表包含空模型名。");
                    var canGenerate = true;
                    if (item.TryGetProperty("supportedGenerationMethods", out var methods) &&
                        methods.ValueKind == JsonValueKind.Array)
                    {
                        canGenerate = false;
                        foreach (var method in methods.EnumerateArray())
                        {
                            if (string.Equals(method.GetString(), "generateContent", StringComparison.Ordinal))
                            {
                                canGenerate = true;
                                break;
                            }
                        }
                    }
                    if (canGenerate && !ids.Contains(name)) ids.Add(name);
                }
            }
            ids.Sort(StringComparer.Ordinal);
            return ids;
        }

        private static string GeminiRoot(string baseUrl)
        {
            var url = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
            if (url.EndsWith("/v1beta", StringComparison.OrdinalIgnoreCase)) return url;
            return url + "/v1beta";
        }

        private static string StripModelsPrefix(string name)
        {
            name = (name ?? string.Empty).Trim();
            const string prefix = "models/";
            return name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? name.Substring(prefix.Length) : name;
        }

        private void RequireKey()
        {
            if (string.IsNullOrWhiteSpace(config.ApiKey))
                throw new InvalidOperationException("Gemini API Key 尚未填写。");
        }

        private static string TrimError(string body)
        {
            body = body ?? string.Empty;
            return body.Length <= 800 ? body : body.Substring(0, 800);
        }

        private static void DumpCall(string requestJson, string responseBody)
        {
            var dir = LlmDumpDir;
            if (string.IsNullOrWhiteSpace(dir)) return;
            try
            {
                System.IO.Directory.CreateDirectory(dir);
                var seq = Interlocked.Increment(ref llmDumpCounter);
                var name = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + "-" + seq.ToString("D3");
                var enc = new UTF8Encoding(true);
                System.IO.File.WriteAllText(
                    System.IO.Path.Combine(dir, name + "-prompt.txt"),
                    DeepSeekClientManager.SanitizeVisionDump(requestJson ?? string.Empty), enc);
                System.IO.File.WriteAllText(
                    System.IO.Path.Combine(dir, name + "-response.txt"),
                    ParseAttempt(responseBody).Content ?? responseBody ?? string.Empty, enc);
                var usage = LlmUsageLogic.FormatDump(LlmUsageLogic.Parse(responseBody));
                if (!string.IsNullOrWhiteSpace(usage))
                    System.IO.File.WriteAllText(
                        System.IO.Path.Combine(dir, name + "-usage.txt"), usage, enc);
            }
            catch
            {
                /* 导出失败不影响主流程 */
            }
        }

        private sealed class GeminiTurn
        {
            public string Role { get; private set; }
            public string Text { get; private set; }
            public List<LlmImagePartData> Images { get; private set; }

            public GeminiTurn(string role, string text, List<LlmImagePartData> images = null)
            {
                Role = role;
                Text = text ?? string.Empty;
                Images = images == null ? new List<LlmImagePartData>() : new List<LlmImagePartData>(images);
            }

            public void Append(string text, List<LlmImagePartData> images)
            {
                Text = Text + "\n" + (text ?? string.Empty);
                if (images == null) return;
                foreach (var image in images)
                    if (image != null) Images.Add(image);
            }

            public List<object> ToParts()
            {
                var parts = new List<object> { new { text = string.IsNullOrWhiteSpace(Text) ? " " : Text } };
                foreach (var image in Images)
                {
                    if (image == null) continue;
                    var bytes = image.ResolveBytes();
                    if (bytes == null || bytes.Length < 32) continue;
                    parts.Add(new
                    {
                        inline_data = new
                        {
                            mime_type = image.ResolveMime(),
                            data = Convert.ToBase64String(bytes)
                        }
                    });
                }
                return parts;
            }
        }

        private sealed class GeminiAttempt
        {
            public string Content { get; private set; }
            public string FinishReason { get; private set; }
            public string Diagnostic { get; private set; }

            public GeminiAttempt(string content, string finishReason, string diagnostic)
            {
                Content = content ?? string.Empty;
                FinishReason = finishReason ?? string.Empty;
                Diagnostic = diagnostic ?? string.Empty;
            }
        }
    }
}
