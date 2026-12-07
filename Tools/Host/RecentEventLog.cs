using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using TraceSoul2.Util;

namespace TraceSoul2.Host
{
    // 在没有网页订阅时也保留历史；回放与订阅在同一锁内完成。
    internal sealed class RecentEventLog : IDisposable
    {
        internal readonly record struct Entry(string Message, bool ConversationChanged = false);
        public const int Capacity = 300;
        private readonly object gate = new object();
        private readonly Queue<Entry> history = new Queue<Entry>();
        private readonly List<Channel<Entry>> subscribers = new List<Channel<Entry>>();
        private bool disposed;

        public Subscription Subscribe()
        {
            var channel = Channel.CreateBounded<Entry>(new BoundedChannelOptions(Capacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            });
            lock (gate)
            {
                if (disposed) throw new ObjectDisposedException(nameof(RecentEventLog));
                foreach (var line in history) channel.Writer.TryWrite(line);
                subscribers.Add(channel);
            }
            return new Subscription(this, channel);
        }

        public void Emit(string message)
        {
            var entry = new Entry(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz") + " " + TraceLogFormat.Normalize(Sanitize(message)));
            lock (gate)
            {
                if (disposed) return;
                history.Enqueue(entry);
                while (history.Count > Capacity) history.Dequeue();
                foreach (var channel in subscribers) channel.Writer.TryWrite(entry);
            }
        }

        public void NotifyConversationChanged()
        {
            lock (gate)
                foreach (var channel in subscribers) channel.Writer.TryWrite(new Entry(null, ConversationChanged: true));
        }

        internal static string Sanitize(string message)
        {
            var value = message ?? string.Empty;
            value = Regex.Replace(value, @"(?i)(?:data:[^,\s""<>]+;base64,|base64://)[a-z0-9+/=\\\s]*", "[图片数据已省略]");
            // 兼容 JSON 转义的 Base64；不让无前缀的大段编码占满日志。
            value = Regex.Replace(value, @"(?:[A-Za-z0-9+/=]|\\u00(?:2[BbFf]|3[Dd])|\\[rn/]){100,}", "[编码数据已省略]");
            value = TraceLogFormat.SingleLine(value);
            return value.Length <= 2000 ? value : value.Substring(0, 2000) + "…[已截断]";
        }

        public void Dispose()
        {
            lock (gate)
            {
                disposed = true;
                foreach (var channel in subscribers) channel.Writer.TryComplete();
                subscribers.Clear();
                history.Clear();
            }
        }

        public sealed class Subscription : IDisposable
        {
            private readonly RecentEventLog owner;
            private readonly Channel<Entry> channel;
            internal Subscription(RecentEventLog owner, Channel<Entry> channel)
            {
                this.owner = owner;
                this.channel = channel;
            }
            public ChannelReader<Entry> Reader => channel.Reader;
            public void Dispose()
            {
                lock (owner.gate)
                {
                    owner.subscribers.Remove(channel);
                    channel.Writer.TryComplete();
                }
            }
        }
    }
}
