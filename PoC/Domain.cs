namespace GoFuture.Poc;

sealed record Scenario(string Group, string Id, string Name, Func<bool, bool> Run);

sealed class ManualClock(DateTimeOffset start)
{
    public DateTimeOffset Now { get; private set; } = start;
    public void Advance(TimeSpan delta) => Now += delta;
}

// --- Booking и сага ---

sealed record Quote(string QuoteId, long FareMinor, DateTimeOffset ValidUntil);

sealed class BookingApi(ManualClock clock, bool checkQuoteExpiry)
{
    public List<string> Published { get; } = [];

    public string Create(string tripId, Quote quote)
    {
        if (checkQuoteExpiry && clock.Now > quote.ValidUntil) return "409 quote_expired";
        Published.Add($"BookingCreated:{tripId}:{quote.FareMinor}");
        return "201";
    }
}

// Долг пассажира в Booking его ячейки: после PaymentReviewResolved(debt) Booking не принимает новые заказы
// пассажира, пока Payments не опубликует PaymentCaptured(debt_collected) по тому же платежу. Оплатить долг
// пассажир может в приложении картой на выбор: Booking выдаёт номер попытки и пишет команду Payments в outbox.
// Без защиты долг не мешает новому заказу.
// Долги ведутся по paymentId: запрет нового заказа действует, пока не погашен последний, каждый долг гасится своей
// попыткой. Пока попытка открыта, новый запрос получает 409; попытку закрывает исход с её номером.
sealed class PassengerDebts(bool enforce, bool perPayment = true, bool idempotentRequests = true)
{
    private sealed class Debt
    {
        public int Attempts { get; set; }
        public int? OpenAttempt { get; set; }
    }

    private readonly Dictionary<string, Dictionary<string, Debt>> _debts = [];   // пассажир → paymentId → долг
    private readonly Dictionary<string, (string Status, DebtPaymentCommand? Command)> _requests = [];
    private readonly HashSet<Guid> _inbox = [];
    private int _consumed;

    private Dictionary<string, Debt> Of(string passengerId) =>
        _debts.TryGetValue(passengerId, out var debts) ? debts : _debts[passengerId] = [];

    public void OnReviewResolved(Guid eventId, string passengerId, string paymentId, string decision)
    {
        if (!_inbox.Add(eventId)) return;
        var debts = Of(passengerId);
        if (decision != "debt")
        {
            debts.Remove(paymentId);                               // разбор оплаты долга: взыскан или списан в убыток
            return;
        }
        if (perPayment || debts.Count == 0) debts.TryAdd(paymentId, new Debt());
        if (debts.TryGetValue(paymentId, out var debt)) debt.OpenAttempt = null;
    }

    public void OnPaymentCaptured(Guid eventId, string passengerId, string paymentId, string reason)
    {
        if (!_inbox.Add(eventId) || reason != "debt_collected") return;   // плата за отмену или поездку запрет не снимает
        Of(passengerId).Remove(paymentId);
    }

    public void OnCaptureFailed(Guid eventId, string passengerId, string paymentId, string reason, int attempt)
    {
        if (!_inbox.Add(eventId) || !Of(passengerId).TryGetValue(paymentId, out var debt)) return;
        if (reason == "debt_attempt_stale" || debt.OpenAttempt == attempt) debt.OpenAttempt = null;
        debt.Attempts = Math.Max(debt.Attempts, attempt);          // номер, который Payments уже видел, не выдаётся снова
    }

    // События Payments по долгам этого пассажира из payment__v1__event.
    public void Consume(IReadOnlyList<DebtOutcome> outcomes, string passengerId)
    {
        for (; _consumed < outcomes.Count; _consumed++)
        {
            var outcome = outcomes[_consumed];
            if (outcome.Event == "PaymentCaptured") OnPaymentCaptured(outcome.EventId, passengerId, outcome.PaymentId, outcome.Reason);
            else OnCaptureFailed(outcome.EventId, passengerId, outcome.PaymentId, outcome.Reason, outcome.Attempt);
        }
    }

    // POST /v1/debts/{paymentId}/payments: повтор запроса с тем же ключом идемпотентности возвращает тот же ответ.
    public (string Status, DebtPaymentCommand? Command) PayDebt(string passengerId, string paymentId, string requestKey,
        string paymentMethod)
    {
        if (idempotentRequests && _requests.TryGetValue(requestKey, out var known)) return known;
        if (!Of(passengerId).TryGetValue(paymentId, out var debt)) return ("404", null);
        if (debt.OpenAttempt is not null) return ("409 debt_payment_in_progress", null);
        debt.Attempts++;
        debt.OpenAttempt = debt.Attempts;
        return _requests[requestKey] = ("202", new DebtPaymentCommand(Guid.NewGuid(), paymentId, debt.Attempts, paymentMethod));
    }

    // Переключение региона: реплика Booking отстала и не видела последние попытки по долгу.
    public void LoseAttempts(string passengerId, string paymentId, int attempts)
    {
        var debt = Of(passengerId)[paymentId];
        debt.Attempts = attempts;
        debt.OpenAttempt = null;
    }

    public string Create(string passengerId) => enforce && Of(passengerId).Count > 0 ? "402 debt_unpaid" : "201";
}

// Плата за позднюю отмену — настройка города: бесплатное окно после назначения водителя (стартовое —
// 3 минуты) и сумма. Плата не берётся, если водитель опоздал на 5 минут и больше от обещанного времени подачи
// (по времени прибытия, а пока едет — по моменту отмены) или не движется к пассажиру (3 минуты без приближения
// к точке подачи — допущение). Водитель, приехавший вовремя, плату получает. Плата целиком идёт водителю.
sealed class CancellationPolicy(TimeSpan freeWindow, long feeMinor, bool checkWindow = true, bool checkDriverLate = true)
{
    public static readonly TimeSpan DriverLateThreshold = TimeSpan.FromMinutes(5);

    public long FeeFor(DateTimeOffset? assignedAt, DateTimeOffset promisedPickupAt, bool driverMoving, DateTimeOffset cancelledAt,
        DateTimeOffset? arrivedAt = null)
    {
        if (assignedAt is not { } assigned) return 0;                          // водитель не назначен
        if (checkWindow && cancelledAt - assigned <= freeWindow) return 0;    // отмена в бесплатном окне
        var late = (arrivedAt ?? cancelledAt) >= promisedPickupAt + DriverLateThreshold;
        var stalled = arrivedAt is null && !driverMoving;
        if (checkDriverLate && (late || stalled)) return 0;
        return feeMinor;
    }
}

// Booking. Заморозка идёт параллельно с проверкой риска и поиском водителя; заказ подтверждается, когда есть
// FraudCheckPassed, DriverAssigned и PaymentHeld. Без подтверждения поездка не начинается.
sealed class BookingSaga(ManualClock clock, bool cancelWhenDriverLost = true, bool confirmNeedsHold = true,
    CancellationPolicy? policy = null, bool confirmNeedsRiskAndDriver = true)
{
    private bool _reassigning, _fraudPassed, _driverAssigned, _paymentHeld;
    private DateTimeOffset? _assignedAt;
    private DateTimeOffset _promisedPickupAt;
    public string Status { get; private set; } = "PENDING";
    public List<(string Event, string Reason)> Published { get; } = [];
    public long CancellationFeeMinor { get; private set; }

    public void OnFraudPassed()
    {
        _fraudPassed = true;
        TryConfirm();
    }

    // eta — обещанное время подачи из DriverAssigned.
    public void OnDriverAssigned(TimeSpan? eta = null)
    {
        _reassigning = false;
        _driverAssigned = true;
        _assignedAt = clock.Now;
        _promisedPickupAt = clock.Now + (eta ?? TimeSpan.FromMinutes(5));
        TryConfirm();
    }

    public void OnPaymentHeld()
    {
        _paymentHeld = true;
        TryConfirm();
    }

    public void OnDriverAssignmentCancelled() => _reassigning = true;

    public string StartTrip()
    {
        if (Status != "CONFIRMED") return "409 not_confirmed";
        Status = "STARTED";
        Published.Add(("TripStarted", ""));
        return "200";
    }

    public void OnDriverNotFound()
    {
        if (Status == "CONFIRMED" && !cancelWhenDriverLost) return;   // ошибка: подтверждённый заказ считается окончательным
        Status = "CANCELLED";
        Published.Add(("BookingCancelled", _reassigning ? "driver_cancelled" : "driver_not_found"));
    }

    // Отмена пассажиром до начала поездки: плату считает правило города, сумма уходит в BookingCancelled.
    // driverMovingToPickup и driverArrivedAt — последний статус DriverApproachChanged по версии и время arrived.
    public void CancelByPassenger(bool driverMovingToPickup = true, DateTimeOffset? driverArrivedAt = null)
    {
        if (Status is not ("PENDING" or "CONFIRMED")) return;
        CancellationFeeMinor = policy?.FeeFor(_assignedAt, _promisedPickupAt, driverMovingToPickup, clock.Now, driverArrivedAt) ?? 0;
        Status = "CANCELLED";
        Published.Add(("BookingCancelled", "passenger"));
    }

    private void TryConfirm()
    {
        if (Status != "PENDING") return;
        if (confirmNeedsRiskAndDriver && (!_fraudPassed || !_driverAssigned)) return;   // без защиты — без риска и водителя
        if (confirmNeedsHold && !_paymentHeld) return;                                  // без защиты — без PaymentHeld
        Status = "CONFIRMED";
        Published.Add(("BookingConfirmed", ""));
    }
}

sealed record TripEvent(Guid EventId, string TripId, long Version, string Status, long CellEpoch = 1);

// Порядок событий сущности — пара (cellEpoch, aggregateVersion): сначала эпоха, затем версия.
sealed class TripView(bool checkVersion)
{
    private readonly HashSet<Guid> _inbox = [];
    private readonly Dictionary<string, (long Epoch, long Version, string Status)> _rows = [];
    public int SkippedStale { get; private set; }

    public void Apply(TripEvent tripEvent)
    {
        if (!_inbox.Add(tripEvent.EventId)) return;
        if (checkVersion && _rows.TryGetValue(tripEvent.TripId, out var row)
            && (row.Epoch, row.Version).CompareTo((tripEvent.CellEpoch, tripEvent.Version)) >= 0)
        {
            SkippedStale++;
            return;
        }
        _rows[tripEvent.TripId] = (tripEvent.CellEpoch, tripEvent.Version, tripEvent.Status);
    }

    public string StatusOf(string tripId) => _rows[tripId].Status;
}

sealed class BookingMigration(Dictionary<string, string> legacy, bool replayOnRollback)
{
    private readonly List<(string TripId, string Status)> _outbox = [];
    private bool _routedToBooking;

    public void Cutover() => _routedToBooking = true;

    public void CreateTrip(string tripId)
    {
        if (!_routedToBooking)
        {
            legacy[tripId] = "PENDING";
            return;
        }
        _outbox.Add((tripId, "PENDING"));                       // запись в БД Booking и outbox после cutover
    }

    public void Rollback()
    {
        _routedToBooking = false;
        if (!replayOnRollback) return;
        foreach (var (tripId, status) in _outbox) legacy.TryAdd(tripId, status);
    }
}

// Строка таблицы исполнителей шага: с какого времени BookingCreated, какая доля заказов (0–100 %) и кто их ведёт.
// Заказы вне доли остаются у монолита.
sealed record RoutingRow(DateTimeOffset From, string Executor, int Share)
{
    // Корзина заказа 0–99 по номеру заказа. FNV-1a, а не string.GetHashCode: хеш одинаков во всех процессах
    // и версиях .NET, поэтому монолит и сервис относят заказ к одной корзине.
    public static int Bucket(string orderKey)
    {
        var hash = 2166136261u;
        foreach (var b in System.Text.Encoding.UTF8.GetBytes(orderKey)) hash = (hash ^ b) * 16777619u;
        return (int)(hash % 100);
    }

    public string OwnerOf(string orderKey) => Share >= 100 || Bucket(orderKey) < Share ? Executor : "monolith";
}

// Исполнитель шага саги на время миграции: строки [с, по) по времени BookingCreated и доля заказов по хешу номера
// заказа. Прошлые строки не меняются, поэтому заказ закреплён за исполнителем своей строки и корзины до конца:
// все шаги заказа идут к одному исполнителю. Раскатка — новые строки с долей 1, 10, 50, 100 %; откат — строка с 0 %.
sealed class StepRouting(ManualClock clock, TimeSpan propagation, bool keepHistory)
{
    private readonly List<RoutingRow> _rows = [new(DateTimeOffset.MinValue, "monolith", 100)];

    public TimeSpan Lead => propagation;
    public List<RoutingRow> Snapshot() => [.. _rows];

    public void SwitchTo(string executor, int share = 100) => Open(clock.Now + propagation, executor, share);

    // Запись в etcd одной транзакцией: строка с началом раньше «сейчас + запас» по часам записи отклоняется,
    // поэтому задержка конвейера из Git не сокращает запас.
    public bool Open(DateTimeOffset from, string executor, int share = 100)
    {
        if (from < clock.Now + propagation) return false;
        if (!keepHistory) _rows.RemoveRange(1, _rows.Count - 1);   // ошибка: одна отметка, история переписана
        _rows.Add(new(from, executor, share));                     // в будущем: конфигурация успевает дойти до всех копий
        return true;
    }

    // orderKey — номер заказа (tripId); корзина считается по нему, а не по ключу события.
    public string OwnerOf(DateTimeOffset bookingCreatedAt, string orderKey = "") => RowAt(_rows, bookingCreatedAt).OwnerOf(orderKey);

    public static RoutingRow RowAt(List<RoutingRow> rows, DateTimeOffset bookingCreatedAt) =>
        rows.Last(row => row.From <= bookingCreatedAt);
}

// Копия таблицы интервалов в экземпляре исполнителя. Копия, подтверждённая в etcd в момент C, решает за заказы
// со временем до C + 4 минуты: любой не известный ей интервал записан позже C и начнётся не раньше C + 5 минут,
// минута оставлена на расхождение часов записи и экземпляра.
sealed class RoutingCopy(StepRouting source, ManualClock clock, bool checkConfirmation)
{
    public static readonly TimeSpan ClockAllowance = TimeSpan.FromMinutes(1);

    private List<RoutingRow> _rows = source.Snapshot();
    private DateTimeOffset _confirmedAt = clock.Now;

    public void Refresh()
    {
        _rows = source.Snapshot();
        _confirmedAt = clock.Now;
    }

    // null — копия могла не видеть строку этого заказа: шаг ждёт, offset не сдвигается.
    public string? OwnerOf(DateTimeOffset bookingCreatedAt, string orderKey = "") =>
        checkConfirmation && bookingCreatedAt >= _confirmedAt + source.Lead - ClockAllowance ? null
        : StepRouting.RowAt(_rows, bookingCreatedAt).OwnerOf(orderKey);
}

enum PayoutState { Due, Accepted, Paid, Failed }

// Ledger Payouts. Completed шлюза по выплате означает «банк принял»: публикуется PayoutSent, а «проведена»
// ставит выписка или status. Отказ после приёма на любом пути возвращает сумму в остаток один раз и
// публикует PayoutFailed. После переключения региона выплаты ждут сверки с выпиской банка за окно RPO.
sealed class PayoutLedger(ManualClock clock, bool waitForReconciliation, bool applyUnknownEntries = true,
    bool trackAccepted = true, bool fenceResults = true)
{
    private readonly Dictionary<string, long> _balance = [];                              // driverId → начислено и не выплачено
    private readonly Dictionary<string, (long Amount, PayoutState State)> _payouts = [];  // payoutId → сумма и состояние
    private readonly HashSet<Guid> _inbox = [];
    private bool _reconciled = true;

    public long CellEpoch { get; init; } = 1;
    public List<(string Event, string PayoutId)> Published { get; } = [];

    // payoutId детерминирован: водитель и дата пакета или номер запроса водителя.
    public static string PayoutId(string driverId, string batchOrRequest) => $"{driverId}:{batchOrRequest}";

    private static string DriverOf(string payoutId) => payoutId[..payoutId.IndexOf(':')];

    public void Accrue(string driverId, long amountMinor) => _balance[driverId] = Balance(driverId) + amountMinor;

    // Начисление привязано к событиям поездки, а не к списанию с пассажира: риск неоплаты несёт платформа.
    // Без защиты (accrueOnTrip=false) Payouts ждёт PaymentCaptured, и водитель неоплаченной поездки ничего не получает.
    private readonly HashSet<string> _accrued = [];                                       // tripId, за которые уже начислено
    private readonly Dictionary<string, (string DriverId, long Amount)> _awaitingCapture = [];
    public bool AccrueOnTrip { get; init; } = true;

    public void OnTripCompleted(Guid eventId, string tripId, string driverId, long driverShareMinor)
    {
        if (!_inbox.Add(eventId)) return;
        if (AccrueOnTrip) AccrueOnce(tripId, driverId, driverShareMinor);
        else _awaitingCapture[tripId] = (driverId, driverShareMinor);
    }

    // Плата за позднюю отмену целиком водителю, по BookingCancelled; без платы начислять нечего.
    public void OnBookingCancelled(Guid eventId, string tripId, string? driverId, long feeMinor)
    {
        if (!_inbox.Add(eventId) || driverId is null || feeMinor <= 0) return;
        if (AccrueOnTrip) AccrueOnce(tripId, driverId, feeMinor);
        else _awaitingCapture[tripId] = (driverId, feeMinor);
    }

    // Используется только в прогоне без защиты: начисление после фактического списания.
    public void OnPaymentCaptured(string tripId)
    {
        if (!AccrueOnTrip && _awaitingCapture.Remove(tripId, out var pending)) AccrueOnce(tripId, pending.DriverId, pending.Amount);
    }

    private void AccrueOnce(string tripId, string driverId, long amountMinor)
    {
        if (_accrued.Add(tripId)) Accrue(driverId, amountMinor);
    }

    // Возврат по вине водителя (решение 20.12): PaymentRefunded с driverRef уменьшает остаток водителя на сумму
    // возврата корректировкой ровно один раз по refundId платежа — копия события с новым eventId остаток не меняет.
    // Без driverRef убыток несёт платформа. Уже выплаченный остаток уходит в минус и гасится следующими начислениями.
    private readonly HashSet<string> _withheld = [];                                      // <paymentId>:<refundId>, уже удержано
    public bool WithholdOncePerRefund { get; init; } = true;

    public void OnPaymentRefunded(RefundedEvent refunded)
    {
        if (!_inbox.Add(refunded.EventId) || refunded.DriverRef is null) return;
        if (!_withheld.Add($"{refunded.PaymentId}:{refunded.RefundId}") && WithholdOncePerRefund) return;
        Accrue(refunded.DriverRef, -refunded.AmountMinor);
    }

    // Остаток может быть отрицательным: сверка учла выплату, а начисление последней поездки ещё не восстановлено.
    public long Balance(string driverId) => _balance.GetValueOrDefault(driverId);

    // Суточный пакет или запрос водителя: выплата на весь начисленный остаток, только если он положителен.
    public void Pay(string driverId, string batchOrRequest)
    {
        var amount = Balance(driverId);
        if (amount <= 0) return;
        _payouts[PayoutId(driverId, batchOrRequest)] = (amount, PayoutState.Due);
        _balance[driverId] = 0;
    }

    public void Promote() => _reconciled = !waitForReconciliation;   // без защиты выплаты идут сразу после promotion

    public void Reconcile(IEnumerable<StatementEntry> statement)
    {
        foreach (var entry in statement)
        {
            var payoutId = entry.IdempotencyKey[..entry.IdempotencyKey.LastIndexOf(':')];
            var state = entry.Status switch
            {
                StatementStatus.Booked => PayoutState.Paid,
                // принята банком: не повторяется, исход придёт следующей выпиской; без защиты — сразу «проведена»
                StatementStatus.Accepted => trackAccepted ? PayoutState.Accepted : PayoutState.Paid,
                _ => PayoutState.Failed,
            };
            if (_payouts.ContainsKey(payoutId)) Transition(payoutId, state);         // без нового вызова
            else if (applyUnknownEntries && state != PayoutState.Failed)
            {
                _payouts[payoutId] = (entry.AmountMinor, state);         // строка не доехала до реплики: создаётся по выписке,
                _balance[DriverOf(payoutId)] = Balance(DriverOf(payoutId)) - entry.AmountMinor;   // остаток уменьшается
            }
        }
        _reconciled = true;
    }

    public List<ProviderCommand> Due() => !_reconciled ? [] : _payouts.Where(entry => entry.Value.State == PayoutState.Due)
        .Select(entry => new ProviderCommand(entry.Key, "payout", $"{entry.Key}:payout",
            clock.Now + TimeSpan.FromSeconds(60), CellEpoch, null, entry.Value.Amount))
        .ToList();

    public List<(string Key, string Reason)> DeadLetters { get; } = [];

    // Результат шлюза применяется, если eventId новый, операция — payout, ключ — <payoutId>:payout и эпохи
    // платежа в результате нет: у выплаты её нет и в команде.
    public void OnResult(ProviderResult result)
    {
        if (fenceResults)
        {
            if (!_inbox.Add(result.EventId)) return;                                   // повтор того же события
            if (result.Operation != "payout" || result.IdempotencyKey != $"{result.PaymentId}:payout"
                || result.PaymentEpoch is not null || !_payouts.ContainsKey(result.PaymentId))
            {
                DeadLetters.Add((result.IdempotencyKey, "result_envelope_mismatch"));   // чужой результат — в DLQ
                return;
            }
        }
        PayoutState? next = result.Outcome switch
        {
            // без защиты «принята» записывается проведённой, и поздний отказ банка теряется
            Outcome.Completed => trackAccepted ? PayoutState.Accepted : PayoutState.Paid,
            Outcome.Declined => PayoutState.Failed,
            _ => null,
        };
        if (next is { } state) Transition(result.PaymentId, state);
    }

    // Переход только вперёд: Due → Accepted → Paid или Failed. Повтор и поздний результат не меняют итог.
    private void Transition(string payoutId, PayoutState next)
    {
        var (amount, current) = _payouts[payoutId];
        var forward = current switch
        {
            PayoutState.Due => next != PayoutState.Due,
            PayoutState.Accepted => next is PayoutState.Paid or PayoutState.Failed,
            _ => false,                                                                // исход уже известен
        };
        if (!forward && fenceResults) return;
        _payouts[payoutId] = (amount, next);
        if (current == PayoutState.Due && next != PayoutState.Failed) Published.Add(("PayoutSent", payoutId));
        if (next != PayoutState.Failed) return;
        _balance[DriverOf(payoutId)] = Balance(DriverOf(payoutId)) + amount;          // отказ после приёма: остаток возвращается
        Published.Add(("PayoutFailed", payoutId));
    }

    public bool IsPaid(string payoutId) => _payouts[payoutId].State == PayoutState.Paid;
    public PayoutState State(string payoutId) => _payouts[payoutId].State;
}

// --- Ячейки и переключение ---

sealed class CellStore(bool checkEpoch)
{
    private long _epoch = 1;
    private readonly Dictionary<string, string> _rows = [];
    public List<string> Reconciliation { get; } = [];

    public void Promote(long epoch) => _epoch = epoch;

    public bool Write(string key, string value, long epoch)
    {
        if (checkEpoch && epoch != _epoch)
        {
            Reconciliation.Add(key);
            return false;
        }
        _rows[key] = value;
        return true;
    }

    public string Read(string key) => _rows[key];
}

// Модель etcd пары ячеек: голосуют основная площадка, резерв и наблюдатель; запись — только при большинстве.
sealed class LeaseStore
{
    public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan PromotionMargin = TimeSpan.FromSeconds(15);

    private static readonly string[] Members = ["primary", "backup", "witness"];
    private readonly HashSet<string> _isolated = [];
    private readonly ManualClock _clock;
    private DateTimeOffset _expiresAt;

    public LeaseStore(ManualClock clock)
    {
        _clock = clock;
        _expiresAt = clock.Now + Ttl;
    }

    public string Writer { get; private set; } = "primary";
    public long Epoch { get; private set; } = 1;

    public void Isolate(string site) => _isolated.Add(site);

    private bool HasQuorum(string site) => !_isolated.Contains(site) && Members.Count(m => !_isolated.Contains(m)) >= 2;

    public bool Renew(string site)
    {
        if (!HasQuorum(site) || Writer != site) return false;
        _expiresAt = _clock.Now + Ttl;
        return true;
    }

    public bool Promote(string site)
    {
        if (Writer == site || !HasQuorum(site) || _clock.Now < _expiresAt + PromotionMargin) return false;
        Writer = site;
        Epoch++;
        _expiresAt = _clock.Now + Ttl;
        return true;
    }
}

sealed class CellSite(string name, LeaseStore lease, ManualClock clock, bool selfFence)
{
    private DateTimeOffset _validUntil;
    private bool _wasWriter;

    public void Heartbeat()
    {
        if (!lease.Renew(name)) return;
        _validUntil = clock.Now + LeaseStore.Ttl;
        _wasWriter = true;
    }

    public void TakeOver()
    {
        if (!lease.Promote(name)) return;
        _validUntil = clock.Now + LeaseStore.Ttl;
        _wasWriter = true;
    }

    // Площадка принимает запись, только пока её lease действителен. Без самоограничения
    // бывший писатель продолжает писать после потери кворума.
    public bool AcceptsWrites => clock.Now < _validUntil || (!selfFence && _wasWriter);
}

// --- Maps ---

sealed record Suggestion(string? Name, long Version, DateTimeOffset AsOf, string Consistency);

sealed class AddressProjection(ManualClock clock, bool checkVersion, bool reportLag)
{
    private static readonly TimeSpan MaxLag = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(5);
    private readonly Dictionary<string, (string Name, long Version, DateTimeOffset ExpiresAt)> _rows = [];
    private DateTimeOffset _asOf;

    public void Apply(string placeId, string name, long sourceVersion, TimeSpan? ttl = null)
    {
        if (checkVersion && _rows.TryGetValue(placeId, out var row) && row.Version >= sourceVersion) return;
        // sourceVersion проверяется до watermark/asOf: старый replay не делает stale-строку fresh.
        _rows[placeId] = (name, sourceVersion, clock.Now + (ttl ?? DefaultTtl));
        _asOf = clock.Now;
    }

    public Suggestion Query(string placeId)
    {
        var found = _rows.TryGetValue(placeId, out var row);
        var consistency = !reportLag ? "fresh"
            : _rows.Count == 0 ? "not_ready"
            : clock.Now - _asOf > MaxLag || (found && row.ExpiresAt <= clock.Now) ? "stale"
            : "fresh";
        return new Suggestion(found ? row.Name : null, found ? row.Version : 0, _asOf, consistency);
    }
}

sealed class RouteRequests(ManualClock clock, bool checkDeadline)
{
    private readonly Dictionary<string, DateTimeOffset> _executeBefore = [];

    public void Request(string requestId, TimeSpan timeout) => _executeBefore[requestId] = clock.Now + timeout;

    public bool Complete(string requestId) =>
        _executeBefore.TryGetValue(requestId, out var deadline) && (!checkDeadline || clock.Now <= deadline);
}

enum MapsResultState { Completed, Failed, Expired }

sealed record MapsResponse(string RequestId, MapsResultState State, string? Route);

sealed class MapsProviderDouble
{
    public bool Fails { get; set; }
    public int Calls { get; private set; }

    public string? Route(string requestId)
    {
        Calls++;
        return Fails ? null : $"route:{requestId}";
    }
}

// Единственная внешняя граница карт: только этот класс вызывает провайдера и журналирует requestId.
// null — площадка без lease: провайдер не вызывается, команда остаётся в Kafka для нового писателя.
sealed class MapsIntegration(ManualClock clock, MapsProviderDouble provider, bool checkBoundary)
{
    private readonly Dictionary<string, MapsResponse> _journal = [];

    public Func<bool>? Lease { get; init; }

    public MapsResponse? Handle(string requestId, DateTimeOffset executeBefore)
    {
        if (_journal.TryGetValue(requestId, out var known)) return known;
        if (clock.Now >= executeBefore) return Save(new MapsResponse(requestId, MapsResultState.Expired, null));
        if (Lease is not null && !Lease()) return null;
        if (!checkBoundary) return new MapsResponse(requestId, MapsResultState.Completed, provider.Route(requestId));
        var route = provider.Route(requestId);
        return Save(new MapsResponse(requestId, route is null ? MapsResultState.Failed : MapsResultState.Completed, route));
    }

    private MapsResponse Save(MapsResponse response)
    {
        _journal[response.RequestId] = response;
        return response;
    }
}

// --- Notification ---

sealed class PushProviderDouble
{
    public int Sent { get; private set; }
    public void Send() => Sent++;
}

// Notification Integration — единственная точка вызова push-провайдеров; повтор notificationId второй push
// не отправляет, площадка без lease не отправляет ничего.
sealed class NotificationIntegration(PushProviderDouble provider)
{
    private readonly HashSet<string> _sent = [];

    public Func<bool>? Lease { get; init; }

    public bool Send(string notificationId)
    {
        if (_sent.Contains(notificationId)) return true;
        if (Lease is not null && !Lease()) return false;
        provider.Send();
        _sent.Add(notificationId);
        return true;
    }
}

// Суточный бюджет провайдера в одной стране: резерв котировок и поездок, остаток — геокодированию и подсказкам.
sealed class QuotaBudget(int daily, bool reserveByPurpose)
{
    private static readonly Dictionary<string, int> ReservedPercent = new() { ["quote"] = 60, ["trip"] = 25 };
    private readonly Dictionary<string, int> _used = [];

    public bool TryTake(string purpose)
    {
        if (_used.Values.Sum() >= daily) return false;
        if (reserveByPurpose)
        {
            var reserved = ReservedPercent.TryGetValue(purpose, out var percent);
            var limit = reserved ? daily * percent / 100 : daily * (100 - ReservedPercent.Values.Sum()) / 100;
            var used = reserved
                ? _used.GetValueOrDefault(purpose)
                : _used.Where(pair => !ReservedPercent.ContainsKey(pair.Key)).Sum(pair => pair.Value);
            if (used >= limit) return false;
        }
        _used[purpose] = _used.GetValueOrDefault(purpose) + 1;
        return true;
    }
}

// --- Партнёры ---

sealed class TenantAccess(Dictionary<string, List<string>> databases, bool trustClaimOnly)
{
    public int Denied { get; private set; }

    public List<string>? ListTrips(string claimTenantId, string? headerTenantId)
    {
        if (trustClaimOnly && headerTenantId is not null && headerTenantId != claimTenantId)
        {
            Denied++;
            return null;
        }
        var tenantId = trustClaimOnly ? claimTenantId : headerTenantId ?? claimTenantId;
        return databases[tenantId];
    }
}

// Кеш ячейки: ключ строится библиотекой из серверного tenant context, а не из ключа вызывающего кода.
sealed class TenantCache(bool scopeByTenant)
{
    private readonly Dictionary<string, string> _store = [];

    private string Key(string tenantId, string key) => scopeByTenant ? $"{tenantId}:{key}" : key;
    public void Put(string tenantId, string key, string value) => _store[Key(tenantId, key)] = value;
    public string? Get(string tenantId, string key) => _store.GetValueOrDefault(Key(tenantId, key));
}

sealed record DeadLetter(string TenantId, string TripId);

// Replay из DLQ: роль дежурного ограничена tenant, конверт сообщения не переписывается.
sealed class DlqReplay(Dictionary<string, List<string>> databases, bool checkTenant)
{
    public int Rejected { get; private set; }

    public void Replay(string operatorTenantScope, DeadLetter message)
    {
        if (checkTenant && message.TenantId != operatorTenantScope)
        {
            Rejected++;
            return;
        }
        var target = checkTenant ? message.TenantId : operatorTenantScope;   // без проверки запись идёт в базу контекста оператора
        databases[target].Add(message.TripId);
    }
}
