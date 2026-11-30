using System;

namespace TraceSoul2.Plugins.Builtin
{
    /// <summary>OneBot 插件提示词。本插件不做决策，只保留会进入对话记录的出站说明。</summary>
    public static class OneBotPlatformPrompts
    {
        public const string SendImageMoment = "[QQ 发送图片]";
        public const string SendStickerMoment = "[QQ 表情：附在文字结尾]";
        public const string SendVoiceMoment = "[QQ 发送语音]";

        public static string Spoken(string text)
        {
            var spoken = OneLine(text, 500);
            return spoken.Length == 0 ? "我说话" : "我说话 " + spoken;
        }

        public static string Expression(string cue)
        {
            var name = OneLine(cue, 40);
            if (name.Length == 0) return "我发表情";
            if (name.Contains("表情", StringComparison.Ordinal)) return "我发表情 " + name;
            return "我发表情 " + name + "的表情";
        }

        public static string Picture(string caption)
        {
            var text = OneLine(caption, 80);
            return text.Length == 0 ? "我发了一张图片" : "我发了一张图片：" + text;
        }

        private static string OneLine(string value, int max)
        {
            var text = string.Join(" ", (value ?? string.Empty)
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)).Trim();
            if (max > 0 && text.Length > max) text = text.Substring(0, max).TrimEnd() + "…";
            return text;
        }
        public const string TextEffectorDescription = "把同伴已经说出口的文字发到当前 QQ 会话。";
        public const string ImageEffectorDescription = "把一张图片发到当前 QQ 会话（file 为本地路径或 URL）。";
    }
}
