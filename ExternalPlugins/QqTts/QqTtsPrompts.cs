namespace TraceSoul2.ExternalPlugins
{
    /// <summary>QQ 语音插件提示词。</summary>
    public static class QqTtsPrompts
    {
        public const string Usage =
            "语音开着时，这轮发出的正文会直接念给她听，不必等她要求，也不必为了发语音另填字段。只有真正要念的字和正文不同时，才填 voice 或 voices。" +
            "3.2 模型可在那些字里自然使用 (sighs)/(laughs)/(emm) 等官方语气词；3及以下模型用 voice_emotion；动作旁白不要念。";
        public const string EffectorDescription = "只在要念的字和即将发出的正文不同时使用；正文本身会在语音开着时直接念出。";
        public const string EffectorBoundary = "QQ语音｜text + emotion（可省略）";
    }
}
