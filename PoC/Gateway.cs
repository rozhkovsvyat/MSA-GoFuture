namespace GoFuture.Poc;

enum Outcome { Completed, Declined, NotExecuted, Unknown }

// Команда шлюзу платёжной системы. PaymentEpoch — эпоха ячейки, в которой создан заказ (cellEpoch из
// BookingCreated); для команды по платежу поле обязательно. У выплаты эпохи платежа нет: null.
// AmountMinor — сумма операции: hold — тариф, capture — итог поездки или плата за отмену, refund — сумма возврата,
// debt_capture — взыскание долга: списание без заморозки с карты, которую выбрал пассажир, у каждой попытки свой ключ.
sealed record ProviderCommand(
    string PaymentId, string Operation, string IdempotencyKey, DateTimeOffset ExecuteBefore, long OperationEpoch,
    long? PaymentEpoch, long AmountMinor = 0)
{
    public bool IsPayment => Operation is "hold" or "capture" or "release" or "refund" or "debt_capture";
    // Токен карты для debt_capture; у остальных операций карта задана заморозкой: null.
    public string? PaymentMethod { get; init; }
}

// Строка выписки банка: наш ключ операции, сумма и статус — принята, проведена или отклонена после приёма.
enum StatementStatus { Accepted, Booked, Rejected }

sealed record StatementEntry(string IdempotencyKey, long AmountMinor, StatementStatus Status);

// Результат шлюза с конвертом: eventId, эпоха площадки шлюза, версия записи журнала по ключу операции,
// эпоха платежа и срок команды, на которую отвечает результат.
sealed record ProviderResult(
    string PaymentId, string Operation, string IdempotencyKey, Outcome Outcome, string ResolvedBy, string? Reference,
    string? Reason = null)
{
    public Guid EventId { get; init; } = Guid.NewGuid();
    public long CellEpoch { get; init; } = 1;
    public long AggregateVersion { get; init; } = 1;
    public long? PaymentEpoch { get; init; }
    public DateTimeOffset ExecuteBefore { get; init; }
}

enum Network { Ok, LoseResponse, DropRequest }

enum ReplyKind { Applied, Declined, NoResponse }

sealed record ProviderReply(ReplyKind Kind, string? Reference, string? Reason = null);

enum StatusKind { Found, NotFound, Unavailable }

sealed record StatusAnswer(StatusKind Kind, Outcome Outcome, string? Reference, string? Reason = null);

// Провайдер без собственной идемпотентности — худший случай для шлюза: каждый вызов даёт эффект.
sealed class ProviderDouble
{
    private readonly Dictionary<string, (Outcome Outcome, string? Reference, string? Reason)> _known = [];
    private readonly Dictionary<string, int> _calls = [];
    private readonly Dictionary<string, long> _amounts = [];
    private readonly HashSet<string> _holds = [];
    private readonly Dictionary<string, long> _captured = [];   // paymentId → списано
    private readonly Dictionary<string, long> _refunded = [];   // paymentId → возвращено
    private readonly HashSet<string> _pending = [];     // выплаты, которые банк принял, но ещё не провёл
    private readonly HashSet<string> _rejected = [];    // выплаты, отклонённые после приёма

    public Network Network { get; set; } = Network.Ok;
    public bool PayoutsPending { get; set; }            // банк проводит выплаты не сразу, а позже
    public bool StatusAvailable { get; set; } = true;
    public HashSet<string> DeclinedOperations { get; } = [];
    public HashSet<string> DeclinedCards { get; } = [];  // карты без средств или заблокированные
    public int Effects { get; private set; }
    public int StatusCalls { get; private set; }

    public ProviderReply Execute(ProviderCommand command)
    {
        if (Network == Network.DropRequest) return new(ReplyKind.NoResponse, null);   // запрос не дошёл, эффекта нет
        _calls[command.IdempotencyKey] = CallsFor(command.IdempotencyKey) + 1;
        if (command.Operation == "release" && !_holds.Contains(command.PaymentId))
            return Decline(command, "no_active_hold");                                // снимать уже нечего
        if (command.Operation == "refund" && CapturedMinor(command.PaymentId) - RefundedMinor(command.PaymentId) < command.AmountMinor)
            return Decline(command, "amount_exceeds_captured");
        if (DeclinedOperations.Contains(command.Operation)) return Decline(command, null);
        if (command.PaymentMethod is { } card && DeclinedCards.Contains(card)) return Decline(command, "card_declined");
        Effects++;
        var reference = $"ref-{Effects}";
        _known[command.IdempotencyKey] = (Outcome.Completed, reference, null);
        _amounts[command.IdempotencyKey] = command.AmountMinor;
        if (command.Operation == "payout" && PayoutsPending) _pending.Add(command.IdempotencyKey);
        if (command.Operation == "hold") _holds.Add(command.PaymentId);
        if (command.Operation == "capture")
        {
            // Списание может быть меньше заморозки (плата за отмену): остаток провайдер освобождает сам.
            _captured[command.PaymentId] = CapturedMinor(command.PaymentId) + command.AmountMinor;
            _holds.Remove(command.PaymentId);
        }
        if (command.Operation == "debt_capture") _captured[command.PaymentId] = CapturedMinor(command.PaymentId) + command.AmountMinor;
        if (command.Operation == "release") _holds.Remove(command.PaymentId);
        if (command.Operation == "refund") _refunded[command.PaymentId] = RefundedMinor(command.PaymentId) + command.AmountMinor;
        return Network == Network.LoseResponse ? new(ReplyKind.NoResponse, null) : new(ReplyKind.Applied, reference);
    }

    private ProviderReply Decline(ProviderCommand command, string? reason)
    {
        _known[command.IdempotencyKey] = (Outcome.Declined, null, reason);
        return Network == Network.LoseResponse ? new(ReplyKind.NoResponse, null) : new(ReplyKind.Declined, null, reason);
    }

    public StatusAnswer Status(string idempotencyKey)
    {
        StatusCalls++;
        if (!StatusAvailable) return new(StatusKind.Unavailable, Outcome.Unknown, null);
        return _known.TryGetValue(idempotencyKey, out var known)
            ? new(StatusKind.Found, known.Outcome, known.Reference, known.Reason)
            : new(StatusKind.NotFound, Outcome.Unknown, null);
    }

    public int CallsFor(string idempotencyKey) => _calls.GetValueOrDefault(idempotencyKey);
    public long CapturedMinor(string paymentId) => _captured.GetValueOrDefault(paymentId);
    // Сбой на стороне провайдера: второе списание по тому же платежу, его находит сверка с отчётом провайдера.
    public void ChargeAgain(string paymentId, long amountMinor) => _captured[paymentId] = CapturedMinor(paymentId) + amountMinor;
    public long RefundedMinor(string paymentId) => _refunded.GetValueOrDefault(paymentId);

    // Выписка банка выплат в нормализованном виде контракта выписки: ключ, сумма и статус.
    public List<StatementEntry> Statement() =>
        _amounts.Where(entry => entry.Key.EndsWith(":payout"))
            .Select(entry => new StatementEntry(entry.Key, entry.Value,
                _pending.Contains(entry.Key) ? StatementStatus.Accepted
                : _rejected.Contains(entry.Key) ? StatementStatus.Rejected : StatementStatus.Booked)).ToList();

    // Банк провёл принятую выплату.
    public void Book(string idempotencyKey) => _pending.Remove(idempotencyKey);

    // Банк отклонил принятую выплату, например счёт водителя закрыт.
    public void Reject(string idempotencyKey)
    {
        _pending.Remove(idempotencyKey);
        _rejected.Add(idempotencyKey);
        _known[idempotencyKey] = (Outcome.Declined, null, "account_closed");
    }

    public bool HasActiveHold(string paymentId) => _holds.Contains(paymentId);

    // Провайдер сам снимает заморозку по сроку авторизации.
    public void ExpireHold(string paymentId) => _holds.Remove(paymentId);
}

enum GatewayDefect
{
    None, NoJournal, TrustLocalDeadline, IgnoreDeadline, StatusTimeoutIsNotFound, TrustJournalAfterPromotion,
    IgnorePaymentEpoch, MissingEpochIsCurrent, StatusWithoutLease,
}

// Шлюз платёжной системы или банка выплат. Журнал пишется до внешнего вызова; известный ключ разрешается
// через status; после executeBefore новый вызов не начинается; NotExecuted — только после NOT_FOUND от
// провайдера. Перед каждым внешним вызовом шлюз проверяет lease своей площадки.
sealed class BankIntegration(ProviderDouble provider, ManualClock clock, GatewayDefect defect = GatewayDefect.None)
{
    // callTimeout 10 с + settleWindow 20 с: NOT_FOUND раньше этого окна может означать вызов, который ещё в пути.
    public static readonly TimeSpan SettleWindow = TimeSpan.FromSeconds(30);

    private sealed class Entry(ProviderCommand command)
    {
        public ProviderCommand Command { get; set; } = command;
        public DateTimeOffset? CallStartedAt { get; set; }
        public ProviderResult? Result { get; set; }
    }

    private readonly Dictionary<string, Entry> _journal = [];
    private readonly Dictionary<string, long> _versions = [];

    public long CellEpoch { get; init; } = 1;
    // Действует ли lease площадки в etcd пары; null — модель без переключения, писатель один.
    public Func<bool>? Lease { get; init; }
    public bool CrashAfterExternalCall { get; set; }
    public List<(string IdempotencyKey, string Reason)> DeadLetters { get; } = [];
    public int Fenced { get; private set; }

    public ProviderResult? Handle(ProviderCommand command)
    {
        // Команда по платежу без paymentEpoch нарушает контракт: в DLQ, провайдер не вызывается.
        if (command.IsPayment && command.PaymentEpoch is null && defect != GatewayDefect.MissingEpochIsCurrent)
        {
            DeadLetters.Add((command.IdempotencyKey, "payment_epoch_missing"));
            return null;
        }

        var now = clock.Now;
        if (defect == GatewayDefect.TrustLocalDeadline && now >= command.ExecuteBefore)
            return Result(command, Outcome.NotExecuted, "local_deadline", null);   // ошибка: локальный срок принят за доказательство

        if (defect != GatewayDefect.NoJournal && _journal.TryGetValue(command.IdempotencyKey, out var known))
        {
            var retryAfterNotExecuted = known.Result is { Outcome: Outcome.NotExecuted }
                                        && command.ExecuteBefore > known.Command.ExecuteBefore;
            if (!retryAfterNotExecuted) return known.Result ?? ResolveByStatus(known);  // ключ известен → status
            known.Command = command;
            known.Result = null;
            known.CallStartedAt = null;
            // Новая попытка с новым сроком; если и он истёк до получения команды — только status.
            return now >= command.ExecuteBefore ? ResolveByStatus(known) : Call(known);
        }

        var entry = new Entry(command);
        if (defect != GatewayDefect.NoJournal) _journal[command.IdempotencyKey] = entry;
        var afterDeadline = now >= command.ExecuteBefore && defect != GatewayDefect.IgnoreDeadline;
        // Выплата сверяется по своей эпохе операции; платёж — по меньшей из эпохи команды и эпохи заказа.
        // В режиме ошибки отсутствующая эпоха платежа считается текущей.
        var paymentEpoch = command.PaymentEpoch ?? (command.IsPayment ? CellEpoch : command.OperationEpoch);
        var originEpoch = defect == GatewayDefect.IgnorePaymentEpoch
            ? command.OperationEpoch                                   // ошибка: смотрит только на эпоху команды
            : Math.Min(command.OperationEpoch, paymentEpoch);
        var olderEpoch = originEpoch < CellEpoch && defect != GatewayDefect.TrustJournalAfterPromotion;
        // Неизвестный ключ после срока или по платежу прошлой эпохи: операцию могла исполнить бывшая площадка,
        // а её журнал и реплика Payments не доехали до резерва. Сначала status.
        return afterDeadline || olderEpoch ? ResolveByStatus(entry) : Call(entry);
    }

    // Плановый повтор status для операций, исход которых ещё не определён.
    public List<ProviderResult> RetryUnknown() =>
        _journal.Values.Where(entry => entry.Result is null).Select(entry => entry.Command).ToList()
            .Select(Handle).OfType<ProviderResult>().ToList();

    // Плановый status по операции, которую банк принял, но ещё не провёл: новый исход публикуется новой версией.
    public ProviderResult? Recheck(string idempotencyKey)
    {
        if (!_journal.TryGetValue(idempotencyKey, out var entry) || !MayCallProvider()) return null;
        var answer = provider.Status(idempotencyKey);
        return answer.Kind == StatusKind.Found && answer.Outcome != entry.Result?.Outcome
            ? Done(entry, answer.Outcome, "status", answer.Reference, answer.Reason)
            : null;
    }

    // Status провайдера недоступен дольше срока разбора: дежурный Payments узнаёт исход у провайдера вне API и вносит
    // его в журнал. Шлюз публикует его обычным результатом с resolvedBy=operator, и Payments применяет его по той же
    // таблице, что и поздний status. Исход, уже записанный в журнал, не переписывается; NotExecuted — только после
    // срока команды, как у NOT_FOUND.
    public ProviderResult? RecordOperatorOutcome(string idempotencyKey, Outcome outcome, string? reference = null,
        string? reason = null)
    {
        if (outcome == Outcome.Unknown || !_journal.TryGetValue(idempotencyKey, out var entry) || entry.Result is not null)
            return null;
        if (outcome == Outcome.NotExecuted && clock.Now < entry.Command.ExecuteBefore + SettleWindow) return null;
        return Done(entry, outcome, "operator", reference, reason);
    }

    // Площадка без действующего lease не вызывает провайдера: команда остаётся в Kafka для нового писателя.
    private bool MayCallProvider()
    {
        if (Lease is null || Lease()) return true;
        Fenced++;
        return false;
    }

    private ProviderResult? Call(Entry entry)
    {
        if (!MayCallProvider()) return null;
        entry.CallStartedAt = clock.Now;                       // CALL_STARTED фиксируется до внешнего вызова
        var reply = provider.Execute(entry.Command);
        if (CrashAfterExternalCall) return null;               // процесс упал до публикации результата
        return reply.Kind switch
        {
            ReplyKind.Applied => Done(entry, Outcome.Completed, "call", reply.Reference),
            ReplyKind.Declined => Done(entry, Outcome.Declined, "call", null, reply.Reason),
            _ => Result(entry.Command, Outcome.Unknown, "call", null),
        };
    }

    private ProviderResult? ResolveByStatus(Entry entry)
    {
        // status — тоже внешний вызов: площадка без lease его не делает. В режиме ошибки lease проверяется
        // только перед операцией.
        if (defect != GatewayDefect.StatusWithoutLease && !MayCallProvider()) return null;
        var answer = provider.Status(entry.Command.IdempotencyKey);
        if (answer.Kind == StatusKind.Found) return Done(entry, answer.Outcome, "status", answer.Reference, answer.Reason);
        if (answer.Kind == StatusKind.Unavailable)
            return defect == GatewayDefect.StatusTimeoutIsNotFound
                ? Done(entry, Outcome.NotExecuted, "status_timeout", null)   // ошибка: таймаут status принят за NOT_FOUND
                : Result(entry.Command, Outcome.Unknown, "status", null);

        var settled = entry.CallStartedAt is not { } started || clock.Now >= started + SettleWindow;
        if (!settled) return Result(entry.Command, Outcome.Unknown, "status", null);
        var mayCall = clock.Now < entry.Command.ExecuteBefore || defect == GatewayDefect.IgnoreDeadline;
        return mayCall ? Call(entry) : Done(entry, Outcome.NotExecuted, "status", null);
    }

    private ProviderResult Done(Entry entry, Outcome outcome, string resolvedBy, string? reference, string? reason = null)
    {
        var result = Result(entry.Command, outcome, resolvedBy, reference, reason);
        entry.Result = result;
        return result;
    }

    // Каждый опубликованный результат по ключу получает следующую версию записи журнала.
    private ProviderResult Result(
        ProviderCommand command, Outcome outcome, string resolvedBy, string? reference, string? reason = null)
    {
        var version = _versions[command.IdempotencyKey] = _versions.GetValueOrDefault(command.IdempotencyKey) + 1;
        return new(command.PaymentId, command.Operation, command.IdempotencyKey, outcome, resolvedBy, reference, reason)
        {
            CellEpoch = CellEpoch,
            AggregateVersion = version,
            PaymentEpoch = command.PaymentEpoch,
            ExecuteBefore = command.ExecuteBefore,
        };
    }
}
