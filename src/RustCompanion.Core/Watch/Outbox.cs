using System.Text.Json;
using System.Text.Json.Serialization;
using RustCompanion.Core.Data;
using RustCompanion.Core.Models;
using RustCompanion.Core.Notifications;
using RustCompanion.Core.Services;

namespace RustCompanion.Core.Watch;

/// <summary>Состояние доставки в одном канале. Pending — будет повторена; Sent — доставлено (повторно не отправляется); Unavailable — канал выключен/не настроен, повтор бесполезен; Failed — не доставлено окончательно.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ChannelStatus { Pending, Sent, Unavailable, Failed }

public sealed class OutboxChannelState
{
    public ChannelStatus Status { get; set; } = ChannelStatus.Pending;
    public string Message { get; set; } = "";
    public int Attempts { get; set; }
    /// <summary>Для Pending: "unavailable" — канал сейчас недоступен (например, нет соединения Rust+), "error" — отправка не удалась.</summary>
    public string Cause { get; set; } = "";
    public string? At { get; set; }
}

public sealed class OutboxState
{
    public Dictionary<string, OutboxChannelState> Channels { get; set; } = new();
    /// <summary>Игровой канал (Team Chat / Overlay) уже вызывался и вернул ответ — известно, какие каналы запрошены.</summary>
    public bool GameAttempted { get; set; }
    /// <summary>Разрешены ли внешние каналы (Telegram/Discord) для этого события; null — ещё не определено.</summary>
    public bool? ExternalAllowed { get; set; }

    [JsonIgnore] public IEnumerable<KeyValuePair<string, OutboxChannelState>> Pending => Channels.Where(c => c.Value.Status == ChannelStatus.Pending);
    public bool IsPending(string ch) => Channels.TryGetValue(ch, out var c) && c.Status == ChannelStatus.Pending;
    public static OutboxState Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new OutboxState();
        try { return JsonSerializer.Deserialize<OutboxState>(json) ?? new OutboxState(); } catch (JsonException) { return new OutboxState(); }
    }
    public string ToJson() => JsonSerializer.Serialize(this);
}

public static class OutboxChannels
{
    public const string Chat = "chat", Overlay = "overlay", EventToast = NotificationDispatcher.EventToastChannel;
    public static string Ru(string ch) => ch switch
    {
        Chat => "Rust+ Team Chat", Overlay => "Overlay", EventToast => "Windows / плашка событий", "telegram" => "Telegram", "discord" => "Discord", _ => ch
    };
}

/// <summary>Событие, которое нужно доставить: тексты фиксируются при создании, поэтому повтор отправляет то же самое сообщение.</summary>
public sealed record OutboxEntry(string Kind, long? WatchId, string Title, string ChatText, string OverlayText, string ExtTitle, string ExtText,
    string ServerName, string ServerHost, long? GroupId, string ThrottleKey);

public sealed record OutboxItem(long Id, string EventKey, long? WatchId, string Kind, string Title, string ChatText, string OverlayText, string ExtTitle, string ExtText,
    string ServerName, string ServerHost, long? GroupId, string ThrottleKey, DateTimeOffset CreatedAt, int Attempts, DateTimeOffset NextAttemptAt, string Status,
    OutboxState State, string LastError, DateTimeOffset UpdatedAt);

public static class OutboxPolicy
{
    /// <summary>Сколько времени событие ещё имеет смысл доставлять: запоздалое «зашёл на сервер» через час только вводит в заблуждение.</summary>
    public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan[] Backoff = { TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10) };
    public static TimeSpan Delay(int attempts) => Backoff[Math.Clamp(attempts - 1, 0, Backoff.Length - 1)];

    public static ChannelStatus FromSource(SourceState s) => s switch
    {
        SourceState.NotConfigured => ChannelStatus.Unavailable,   // не настроен — повтор не поможет, пока пользователь не настроит
        SourceState.AccessDenied => ChannelStatus.Failed,         // токен/вебхук недействителен
        _ => ChannelStatus.Pending                               // нет ответа, лимит, временная ошибка — повторяем
    };

    public static string StatusRu(OutboxChannelState c) => c.Status switch
    {
        ChannelStatus.Sent => "отправлено",
        ChannelStatus.Pending when c.Cause == "unavailable" => "канал недоступен, повтор позже",
        ChannelStatus.Pending => "ожидает повторной попытки",
        ChannelStatus.Unavailable => "канал недоступен",
        _ => "ошибка"
    };
}

/// <summary>Хранилище очереди. Регистрация события и ключ дедупликации записываются в одной транзакции: событие не теряется и не задваивается ни при сбое, ни при перезапуске.</summary>
public sealed class NotificationOutboxRepository
{
    private readonly Database _db;
    public NotificationOutboxRepository(Database db) { _db = db; }

    /// <summary>true — событие новое (ключ записан и, если задано, добавлено в очередь); false — уже обрабатывалось (в том числе прежними версиями до обновления).</summary>
    public Task<bool> RegisterEventAsync(string key, DateTimeOffset at, OutboxEntry? entry, DateTimeOffset now, CancellationToken ct = default) =>
        _db.RunAsync(c =>
        {
            using var tx = c.BeginTransaction();
            using (var mark = Sql.Cmd(c, "INSERT OR IGNORE INTO notified_events(event_key,at) VALUES(@k,@a)", ("@k", key), ("@a", Sql.Iso(at))))
            { mark.Transaction = tx; if (mark.ExecuteNonQuery() == 0) { tx.Rollback(); return false; } }
            if (entry is not null)
                using (var ins = Sql.Cmd(c, @"INSERT OR IGNORE INTO notification_outbox(event_key,watch_id,kind,title,chat_text,overlay_text,ext_title,ext_text,server_name,server_host,group_id,throttle_key,created_at,next_attempt_at,status,state_json,updated_at)
                    VALUES(@k,@w,@kind,@t,@ct,@ot,@et,@ex,@sn,@sh,@g,@th,@now,@now,'pending','{}',@now)",
                    ("@k", key), ("@w", entry.WatchId), ("@kind", entry.Kind), ("@t", entry.Title), ("@ct", entry.ChatText), ("@ot", entry.OverlayText),
                    ("@et", entry.ExtTitle), ("@ex", entry.ExtText), ("@sn", entry.ServerName), ("@sh", entry.ServerHost), ("@g", entry.GroupId), ("@th", entry.ThrottleKey), ("@now", Sql.Iso(now))))
                { ins.Transaction = tx; ins.ExecuteNonQuery(); }
            tx.Commit();
            return true;
        }, ct);

    private const string Cols = "id,event_key,watch_id,kind,title,chat_text,overlay_text,ext_title,ext_text,server_name,server_host,group_id,throttle_key,created_at,attempts,next_attempt_at,status,state_json,last_error,updated_at";

    private static OutboxItem Map(Microsoft.Data.Sqlite.SqliteDataReader r) => new(
        r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetInt64(2), r.GetString(3), r.GetString(4), r.GetString(5), r.GetString(6), r.GetString(7), r.GetString(8),
        r.GetString(9), r.GetString(10), r.IsDBNull(11) ? null : r.GetInt64(11), r.GetString(12), Sql.ParseIso(r.GetValue(13))!.Value, r.GetInt32(14), Sql.ParseIso(r.GetValue(15))!.Value,
        r.GetString(16), OutboxState.Parse(r.GetString(17)), r.GetString(18), Sql.ParseIso(r.GetValue(19))!.Value);

    public Task<IReadOnlyList<OutboxItem>> ListDueAsync(DateTimeOffset now, int limit, CancellationToken ct = default) =>
        _db.RunAsync<IReadOnlyList<OutboxItem>>(c =>
        {
            using var cmd = Sql.Cmd(c, $"SELECT {Cols} FROM notification_outbox WHERE status='pending' AND next_attempt_at<=@now ORDER BY id LIMIT @l", ("@now", Sql.Iso(now)), ("@l", limit));
            using var r = cmd.ExecuteReader(); var l = new List<OutboxItem>(); while (r.Read()) l.Add(Map(r)); return l;
        }, ct);

    public Task<IReadOnlyList<OutboxItem>> ListRecentAsync(int limit, CancellationToken ct = default) =>
        _db.RunAsync<IReadOnlyList<OutboxItem>>(c =>
        {
            using var cmd = Sql.Cmd(c, $"SELECT {Cols} FROM notification_outbox ORDER BY id DESC LIMIT @l", ("@l", limit));
            using var r = cmd.ExecuteReader(); var l = new List<OutboxItem>(); while (r.Read()) l.Add(Map(r)); return l;
        }, ct);

    public Task UpdateAsync(long id, int attempts, DateTimeOffset next, string status, OutboxState state, string lastError, DateTimeOffset now, CancellationToken ct = default) =>
        _db.RunAsync(c =>
        {
            using var cmd = Sql.Cmd(c, "UPDATE notification_outbox SET attempts=@a,next_attempt_at=@n,status=@s,state_json=@j,last_error=@e,updated_at=@u WHERE id=@id",
                ("@a", attempts), ("@n", Sql.Iso(next)), ("@s", status), ("@j", state.ToJson()), ("@e", lastError), ("@u", Sql.Iso(now)), ("@id", id));
            cmd.ExecuteNonQuery();
        }, ct);

    /// <summary>Удаляет давно завершённые записи журнала (ожидающие доставки не трогает).</summary>
    public Task<int> PruneAsync(DateTimeOffset olderThan, CancellationToken ct = default) =>
        _db.RunAsync(c => { using var cmd = Sql.Cmd(c, "DELETE FROM notification_outbox WHERE status<>'pending' AND updated_at<@t", ("@t", Sql.Iso(olderThan))); return cmd.ExecuteNonQuery(); }, ct);
}

/// <summary>Понятное описание записи очереди для журнала доставки.</summary>
public static class OutboxJournal
{
    public static string Overall(OutboxItem i) => i.Status switch
    {
        "pending" => $"ожидает повторной попытки (попытка {i.Attempts + 1}, следующая {i.NextAttemptAt.ToLocalTime():HH:mm:ss})",
        "failed" => "не доставлено",
        _ => "доставлено"
    };

    public static string Line(OutboxItem i)
    {
        var kind = i.Kind == "join" ? "Вход" : "Выход";
        var channels = i.State.Channels.Count == 0
            ? (i.Status == "pending" ? "ещё не отправлялось" : "нет включённых каналов")
            : string.Join("; ", i.State.Channels.Select(c => $"{OutboxChannels.Ru(c.Key)}: {OutboxPolicy.StatusRu(c.Value)}"));
        return $"{i.CreatedAt.ToLocalTime():HH:mm:ss} · {kind} · {i.Title} — {Overall(i)}. {channels}" + (i.LastError.Length > 0 && i.Status != "done" ? $" [{i.LastError}]" : "");
    }
}

/// <summary>
/// Доставляет события из очереди. Каждый канал учитывается отдельно: доставленное не отправляется повторно, ошибка одного канала не блокирует остальные,
/// недоступный канал повторяется с нарастающей паузой до истечения срока. Исключения не прерывают обработку остальных событий.
/// </summary>
public sealed class WatchOutboxProcessor
{
    private readonly NotificationOutboxRepository _repo; private readonly IGameNotifier? _game; private readonly NotificationDispatcher _dispatcher;
    private readonly IClock _clock; private readonly DiagnosticsService? _diag;

    public WatchOutboxProcessor(NotificationOutboxRepository repo, IGameNotifier? game, NotificationDispatcher dispatcher, IClock clock, DiagnosticsService? diag = null)
    { _repo = repo; _game = game; _dispatcher = dispatcher; _clock = clock; _diag = diag; }

    public async Task<int> ProcessDueAsync(CancellationToken ct)
    {
        var due = await _repo.ListDueAsync(_clock.UtcNow, 50, ct);
        foreach (var item in due)
        {
            ct.ThrowIfCancellationRequested();
            try { await ProcessOneAsync(item, ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _diag?.Record("Очередь уведомлений", SourceState.Error, ex.GetType().Name + ": " + ex.Message);
                var now = _clock.UtcNow;
                try { await _repo.UpdateAsync(item.Id, item.Attempts + 1, now + OutboxPolicy.Delay(item.Attempts + 1), "pending", item.State, ex.Message, now, ct); } catch (Exception) { }
            }
        }
        return due.Count;
    }

    private static void Apply(OutboxState st, string channel, DeliveryOutcome o)
    {
        if (!o.Attempted) return;
        st.Channels.TryGetValue(channel, out var cur); cur ??= new OutboxChannelState();
        cur.Attempts++; cur.Message = o.Detail;
        if (o.Success) { cur.Status = ChannelStatus.Sent; cur.Cause = ""; }
        else if (o.Failure == DeliveryFailure.Disabled) { cur.Status = ChannelStatus.Unavailable; cur.Cause = ""; }
        else { cur.Status = ChannelStatus.Pending; cur.Cause = o.Failure == DeliveryFailure.Unavailable ? "unavailable" : "error"; }
        st.Channels[channel] = cur;
    }

    private async Task ProcessOneAsync(OutboxItem it, CancellationToken ct)
    {
        var st = it.State; var lastError = "";

        // 1) игровые каналы: Rust+ Team Chat и Overlay (какие из них запрошены — решают настройки «Игровые уведомления»)
        var chatPending = st.IsPending(OutboxChannels.Chat); var overlayPending = st.IsPending(OutboxChannels.Overlay);
        if (_game is not null && (!st.GameAttempted || chatPending || overlayPending))
        {
            int? only = st.GameAttempted ? (chatPending && overlayPending ? (int)NotifyChannel.Both : chatPending ? (int)NotifyChannel.TeamChat : (int)NotifyChannel.Overlay) : null;
            var kind = it.Kind == "join" ? GameNotifyKind.PlayerJoin : GameNotifyKind.PlayerExit;
            try
            {
                var res = await _game.NotifyAsync(new GameNotification(kind, it.ChatText, it.OverlayText, null, string.IsNullOrEmpty(it.ServerHost) ? null : it.ServerHost, only), ct);
                st.GameAttempted = true;
                Apply(st, OutboxChannels.Chat, res.Chat); Apply(st, OutboxChannels.Overlay, res.Overlay);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { lastError = "игровой канал: " + ex.Message; _diag?.Record("Очередь уведомлений", SourceState.Error, lastError); }
        }

        // 2) Windows/плашка события и внешние каналы (Telegram, Discord)
        var externalPending = st.Pending.Any(c => c.Key != OutboxChannels.Chat && c.Key != OutboxChannels.Overlay);
        if (st.ExternalAllowed is null || externalPending)
        {
            var done = st.Channels.Where(c => c.Value.Status != ChannelStatus.Pending).Select(c => c.Key).ToHashSet();
            if (st.ExternalAllowed is not null) done.Add(OutboxChannels.EventToast);   // плашка уже показана: повторно не показываем
            try
            {
                var dr = await _dispatcher.DispatchDetailedAsync(new NotificationMessage(it.Kind == "join" ? NotifyKind.Join : NotifyKind.Exit, it.ExtTitle, it.ExtText, it.ThrottleKey, it.GroupId), done, st.ExternalAllowed, ct);
                st.ExternalAllowed = dr.ExternalAllowed ?? st.ExternalAllowed;
                foreach (var r in dr.Channels)
                {
                    if (r.Outcome == DispatchOutcome.NotRequested) continue;
                    st.Channels.TryGetValue(r.Channel, out var cur); cur ??= new OutboxChannelState();
                    cur.Attempts++; cur.Message = r.Message;
                    cur.Status = r.Outcome == DispatchOutcome.Sent ? ChannelStatus.Sent : OutboxPolicy.FromSource(r.State);
                    cur.Cause = cur.Status == ChannelStatus.Pending ? "error" : "";
                    st.Channels[r.Channel] = cur;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { lastError = "внешние каналы: " + ex.Message; _diag?.Record("Очередь уведомлений", SourceState.Error, lastError); }
        }

        // 3) итог: что осталось доставить, когда повторять и когда сдаться
        var now = _clock.UtcNow; var attempts = it.Attempts + 1;
        var gameUnknown = _game is not null && !st.GameAttempted;          // игровой канал ни разу не ответил — неизвестно, что запрошено
        var externalUnknown = st.ExternalAllowed is null;
        var pending = st.Pending.ToList();
        if (pending.Count > 0 || gameUnknown || externalUnknown)
        {
            if (now - it.CreatedAt < OutboxPolicy.Ttl)
            {
                await _repo.UpdateAsync(it.Id, attempts, now + OutboxPolicy.Delay(attempts), "pending", st, lastError, now, ct);
                return;
            }
            foreach (var p in pending) { p.Value.Status = ChannelStatus.Failed; p.Value.Message = $"не доставлено за {(int)OutboxPolicy.Ttl.TotalMinutes} мин: {p.Value.Message}"; }
            if (gameUnknown) lastError = $"не доставлено за {(int)OutboxPolicy.Ttl.TotalMinutes} мин: {lastError}";
        }
        var anyFailed = st.Channels.Values.Any(c => c.Status == ChannelStatus.Failed) || gameUnknown || externalUnknown;
        var anySent = st.Channels.Values.Any(c => c.Status == ChannelStatus.Sent);
        var anyUnavailable = st.Channels.Values.Any(c => c.Status == ChannelStatus.Unavailable);
        var status = anyFailed || (!anySent && anyUnavailable) ? "failed" : "done";
        await _repo.UpdateAsync(it.Id, attempts, now, status, st, lastError, now, ct);
    }
}
