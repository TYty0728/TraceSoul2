using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using SQLite;

namespace TraceSoul2.Host
{
    [Table("migration_review_attempts")]
    public sealed class DailyBuildAttempt
    {
        [PrimaryKey] public string Id { get; set; }
        public string DayKey { get; set; }
        public string Status { get; set; }
        public string Stage { get; set; }
        public string Error { get; set; }
        public long StartedUnixMs { get; set; }
        public long FinishedUnixMs { get; set; }
    }

    public sealed class DailyReviewState
    {
        public string DayKey { get; set; }
        public string Status { get; set; }
        public string Error { get; set; }
        public long UpdatedUnixMs { get; set; }
        public int RetryCount { get; set; }
        public long NextRetryUnixMs { get; set; }
    }

    // 与日构建共用 migration.sqlite3。读取不建表、不清状态，不调用模型。
    public static class DailyBuildHistory
    {
        internal static string RequestStage(string prompt)
        {
            var text = prompt ?? "";
            var heading = Regex.Match(text, @"【(\d+/\d+ [^】]{1,32})】");
            if (!heading.Success) heading = Regex.Match(text, @"【([^】]{1,40})】");
            return heading.Success ? heading.Groups[1].Value : null;
        }

        internal static string DisplayStage(string stage)
            => stage?.StartsWith("我的人格（本轮逻辑请求 ", StringComparison.Ordinal) == true
                ? "复盘请求（旧版阶段未标明）" : stage;

        public static List<DailyReviewState> ReadStates(string path)
        {
            if (!File.Exists(path)) return new List<DailyReviewState>();
            using var db = new SQLiteConnection(path, SQLiteOpenFlags.ReadOnly);
            db.BusyTimeout = TimeSpan.FromSeconds(5);
            if (!HasTable(db, "migration_review_state")) return new List<DailyReviewState>();
            var retry = db.GetTableInfo("migration_review_state").Any(x => x.Name == "NextRetryUnixMs")
                ? ",RetryCount,NextRetryUnixMs" : "";
            return db.Query<DailyReviewState>("SELECT DayKey,Status,Error,UpdatedUnixMs" + retry + " FROM migration_review_state ORDER BY DayKey");
        }

        public static List<DailyBuildAttempt> ReadAttempts(string path, string target)
        {
            if (!File.Exists(path)) return new List<DailyBuildAttempt>();
            using var db = new SQLiteConnection(path, SQLiteOpenFlags.ReadOnly);
            db.BusyTimeout = TimeSpan.FromSeconds(5);
            if (!HasTable(db, "migration_review_attempts")) return new List<DailyBuildAttempt>();
            return db.Query<DailyBuildAttempt>("SELECT * FROM migration_review_attempts WHERE DayKey<=? ORDER BY StartedUnixMs DESC LIMIT 30", target);
        }

        public static void RecoverInterrupted(string path, string reason)
        {
            if (!File.Exists(path)) return;
            using var db = new SQLiteConnection(path);
            db.BusyTimeout = TimeSpan.FromSeconds(5);
            db.RunInTransaction(() => {
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (HasTable(db, "migration_review_attempts"))
                    db.Execute("UPDATE migration_review_attempts SET Status='interrupted', Error=?, FinishedUnixMs=? WHERE Status='running'", reason, now);
                if (HasTable(db, "migration_review_state"))
                    db.Execute("UPDATE migration_review_state SET Status='interrupted', Error=?, UpdatedUnixMs=? WHERE Status='running'", reason, now);
            });
        }

        private static bool HasTable(SQLiteConnection db, string name)
            => db.ExecuteScalar<int>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=?", name) > 0;

        public static string Start(SQLiteConnection db, string day, DailyReviewState previous)
        {
            db.CreateTable<DailyBuildAttempt>();
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var id = Guid.NewGuid().ToString("N");
            db.RunInTransaction(() =>
            {
                // 首次升级时，把即将被 running 覆盖的旧错误也保留下来。
                if (previous != null && previous.Status == "failed" &&
                    db.ExecuteScalar<int>("SELECT COUNT(*) FROM migration_review_attempts WHERE DayKey=?", day) == 0)
                    db.Insert(new DailyBuildAttempt { Id = "legacy:" + day, DayKey = day, Status = "failed",
                        Stage = "旧版本未记录阶段", Error = previous.Error,
                        StartedUnixMs = previous.UpdatedUnixMs, FinishedUnixMs = previous.UpdatedUnixMs });
                db.Execute("UPDATE migration_review_attempts SET Status='interrupted', FinishedUnixMs=? WHERE DayKey=? AND Status='running'", now, day);
                db.Insert(new DailyBuildAttempt { Id = id, DayKey = day, Status = "running", Stage = "初始化", StartedUnixMs = now });
            });
            return id;
        }

        public static void Stage(SQLiteConnection db, string id, string stage)
        {
            if (id != null) db.Execute("UPDATE migration_review_attempts SET Stage=? WHERE Id=? AND Status='running'", stage, id);
        }

        public static void Finish(SQLiteConnection db, string id, string status, string error)
        {
            if (id != null) db.Execute("UPDATE migration_review_attempts SET Status=?, Error=?, FinishedUnixMs=? WHERE Id=? AND Status='running'",
                status, error ?? "", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), id);
        }
    }

    public sealed class DailyBuildIssue
    {
        public string Day { get; set; }
        public string Status { get; set; }
        public string Stage { get; set; }
        public string Reason { get; set; }
    }

    public sealed class DailyBuildPlan
    {
        public string Day { get; set; }
        public List<string> Days { get; set; } = new List<string>();
        public List<DailyBuildIssue> HistoricalFailures { get; set; } = new List<DailyBuildIssue>();
        public List<DailyBuildIssue> RecentAttempts { get; set; } = new List<DailyBuildIssue>();
        public List<DailyBuildIssue> PendingReviews { get; set; } = new List<DailyBuildIssue>();
        public List<string> Blockers { get; set; } = new List<string>();
        public string ProviderId { get; set; }
        public string Model { get; set; }
        public string OrganizerProviderId { get; set; }
        public string OrganizerModel { get; set; }
        public float ReviewTemperature { get; set; }
        public bool ProviderOverride { get; set; }
        public bool Busy { get; set; }
        public bool PeriodReviewPending { get; set; }
        public bool Ready => !Busy && Blockers.Count == 0 && (Days.Count > 0 || PeriodReviewPending);
    }

    internal static class PeriodReviewSchedule
    {
        internal const string CursorOwner = "closed-ladder-period";

        internal static DateTime MondayOf(DateTime day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));

        internal static string Latest(string saved, IEnumerable<string> periods)
        {
            var existing = periods.OrderBy(key => key, StringComparer.Ordinal).LastOrDefault();
            return string.CompareOrdinal(saved, existing) > 0 ? saved : existing;
        }

        internal static IEnumerable<DateTime> DueWeeks(DateTime through, IEnumerable<string> days, string cursor)
            => days.Select(ParseDay).Select(MondayOf).Distinct().OrderBy(week => week)
                .Where(week => week.AddDays(6) <= through &&
                    string.CompareOrdinal(week.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), cursor) > 0);

        internal static IEnumerable<string> DueMonths(DateTime through, IEnumerable<string> weeks, string cursor)
            => weeks.Select(week => week.Substring(0, 7)).Distinct(StringComparer.Ordinal)
                .OrderBy(month => month, StringComparer.Ordinal)
                .Where(month => string.CompareOrdinal(month, cursor) > 0 &&
                    MondayOf(ParseDay(month + "-01").AddMonths(1).AddDays(-1)).AddDays(6) <= through);

        internal static DateTime ParseDay(string day)
            => DateTime.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    public static class DailyBuildPreflight
    {
        public static bool ValidDay(string day) => DateTime.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out _);

        public static DailyBuildPlan Plan(string target, string closedDay, IEnumerable<string> unbuilt,
            IEnumerable<DailyReviewState> states, IEnumerable<DailyBuildAttempt> attempts, IEnumerable<string> pendingPublic = null,
            bool includePendingReviews = true)
        {
            if (!ValidDay(target) || string.CompareOrdinal(target, closedDay) > 0)
                throw new ArgumentException("请选择已结束的记忆日（yyyy-MM-dd），最晚为 " + closedDay + "。");
            var result = new DailyBuildPlan { Day = target };
            var rows = states.ToList();
            if (rows.Any(x => !ValidDay(x.DayKey))) result.Blockers.Add("历史构建记录包含异常日期，请先检查迁移数据库。");
            rows = rows.Where(x => ValidDay(x.DayKey) && string.CompareOrdinal(x.DayKey, target) <= 0).ToList();
            var done = rows.Where(x => x.Status == "done").Select(x => x.DayKey).ToHashSet(StringComparer.Ordinal);
            var unfinished = rows.Where(x => x.Status != "done" && x.Status != "pending" && x.Status != "deferred" && x.Status != "waiting").ToList();
            var pending = rows.Where(x => x.Status == "pending" || x.Status == "deferred" || x.Status == "waiting").ToList();
            var due = pending.Where(x => x.NextRetryUnixMs > 0 && x.NextRetryUnixMs <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() && x.RetryCount < 3)
                .Select(x => x.DayKey).ToHashSet(StringComparer.Ordinal);
            foreach (var waiting in pending.Where(x => x.Status == "waiting"))
                if (!rows.Any(x => x.Status != "done" && string.CompareOrdinal(x.DayKey, waiting.DayKey) < 0)) due.Add(waiting.DayKey);
            result.PendingReviews = pending.Select(x => new DailyBuildIssue { Day = x.DayKey,
                Status = x.Status, Stage = x.Status == "waiting" ? "等待前置任务" : x.Status == "deferred" ? "已保存进度，等待续做" : "等待续做", Reason = x.Error }).ToList();
            var history = attempts.OrderByDescending(x => x.StartedUnixMs).ToList();
            result.HistoricalFailures = unfinished.Select(x => new DailyBuildIssue
            {
                Day = x.DayKey, Status = x.Status,
                Stage = DailyBuildHistory.DisplayStage(history.FirstOrDefault(a => a.DayKey == x.DayKey)?.Stage) ?? "旧版本未记录阶段",
                Reason = x.Status == "running" ? "上次构建未正常结束" : FailureProtection.SafeReason(new InvalidOperationException(x.Error))
            }).ToList();
            result.RecentAttempts = history.Select(x => new DailyBuildIssue
            {
                Day = x.DayKey, Status = x.Status, Stage = DailyBuildHistory.DisplayStage(x.Stage),
                Reason = x.Status == "done" ? "完成" : x.Status == "pending" || x.Status == "deferred" || x.Status == "waiting" ? x.Error : x.Status == "running" || x.Status == "interrupted"
                    ? "未正常结束或仍在运行" : FailureProtection.SafeReason(new InvalidOperationException(x.Error))
            }).ToList();
            var publicOnly = (pendingPublic ?? Array.Empty<string>()).ToHashSet(StringComparer.Ordinal);
            var publicDays = publicOnly;
            var unbuiltDays = unbuilt.ToHashSet(StringComparer.Ordinal);
            var pendingDays = pending.Select(x => x.DayKey).ToHashSet(StringComparer.Ordinal);
            result.Days = unbuiltDays.Concat(publicDays).Concat(unfinished.Select(x => x.DayKey))
                .Concat(includePendingReviews ? pendingDays : due).Append(target)
                .Where(x => ValidDay(x) && string.CompareOrdinal(x, target) <= 0 &&
                    (!done.Contains(x) || publicDays.Contains(x) || unbuiltDays.Contains(x)) &&
                    (includePendingReviews || !pendingDays.Contains(x) || due.Contains(x) || (pending.Any(p => p.DayKey == x && p.RetryCount == 0) && publicOnly.Contains(x))))
                .Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
            return result;
        }

        // 手动与自动构建共用同一个顺序执行器；先完成旧日，任一天失败立刻收口。
        public static async System.Threading.Tasks.Task<bool> RunInOrderAsync(IEnumerable<string> days,
            Func<string, System.Threading.Tasks.Task<int>> run)
        {
            foreach (var day in days.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
                if (await run(day) != 0) return false;
            return true;
        }
    }
}
