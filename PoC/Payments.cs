namespace GoFuture.Poc;

enum PaymentState { Authorizing, Authorized, Unknown, CapturePending, Captured, ReleasePending, Released, Failed, Review, Debt, WrittenOff }

enum RefundState { Pending, Unknown, Refunded, Failed, Review }

enum PaymentsDefect
{
    None, TimeoutIsDecline, DropLateResults, NoReview, NoRetryLimit, ForgetEarlyCompletion, IgnoreNoActiveHold,
    IgnoreEventVersion, NoResultFencing, CaptureWholeHoldOnCancel, RefundKeyFromEvent, TrustAnyRefundSender,
    ForgetRefundLateResult, TrustResultEnvelope, NoRefundAmountCheck, DebtReusesKey, DebtAttemptGuardsOff,
    DebtUnknownForever, DuplicateRefundFromFare, DropReviewResults, OperatorClosesUnknown, DebtLooseKey,
    DebtRetryGenericKey, AllowRefundIdColon, DebtFromFare,
}

// Команда возврата из топика payment-refund__v1__command. RefundId — ключ заявки или правила автоматического
// возврата; Initiator — отправитель из конверта, ACL топика пускает только поддержку и правила возврата.
// DriverRef — водитель, вину которого подтвердила поддержка; Payments его не толкует и передаёт в PaymentRefunded.
sealed record RefundCommand(Guid EventId, string RefundId, string PaymentId, long AmountMinor, string Initiator, string Reason,
    string? DriverRef = null);

// Поля PaymentRefunded, которые читает Payouts: возврат с DriverRef удерживается из начисления этого водителя.
sealed record RefundedEvent(Guid EventId, string PaymentId, string RefundId, long AmountMinor, string? DriverRef);

// Команда взыскания долга: пассажир оплатил долг в приложении через Booking API картой на выбор, в том числе новой.
// Attempt — номер попытки, который Booking выдаёт в одной транзакции с outbox; повтор запроса приложения с тем же
// ключом идемпотентности получает тот же номер.
sealed record DebtPaymentCommand(Guid EventId, string PaymentId, int Attempt, string PaymentMethod);

// Ответ Payments по оплате долга в payment__v1__event: PaymentCaptured(debt_collected) или PaymentCaptureFailed
// с причиной debt_collection, debt_attempt_in_progress или debt_attempt_stale и номером попытки.
sealed record DebtOutcome(Guid EventId, string PaymentId, string Event, string Reason, int Attempt);

// Локальная машина состояний Payments: владелец денежного состояния поездки, а не оркестратор саги.
sealed class Payments(ManualClock clock, PaymentsDefect defect = PaymentsDefect.None)
{
    public static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(60);
    // hold, release и refund держат или возвращают деньги пассажира, поэтому их неизвестный исход разбирают раньше.
    public static readonly TimeSpan PassengerMoneyUnknownLimit = TimeSpan.FromHours(1);
    public static readonly TimeSpan CaptureUnknownLimit = TimeSpan.FromHours(24);
    public const int NotExecutedLimit = 3;
    public const long DefaultFareMinor = 45_000;
    // Команду возврата отправляют только сервис поддержки (решение оператора по заявке пассажира)
    // и правила автоматического возврата. Дежурный инженер возврат не инициирует.
    public static readonly string[] RefundInitiators = ["support", "refund_rules"];

    private sealed class Refund
    {
        public long AmountMinor { get; init; }
        public string? Line { get; init; }                     // номер разбора double_charge: возврат по строке лишнего списания
        public string? DriverRef { get; init; }                // водитель, вину которого подтвердила поддержка
        public RefundState State { get; set; } = RefundState.Pending;
        public DateTimeOffset ExecuteBefore { get; set; }
        public DateTimeOffset UnknownSince { get; set; }
        public int NotExecutedInRow { get; set; }
    }

    private sealed class Payment
    {
        public PaymentState State { get; set; } = PaymentState.Authorizing;
        public string? PendingOperation { get; set; }
        public DateTimeOffset PendingExecuteBefore { get; set; }
        public long PendingAmountMinor { get; set; }
        public bool CancelRemembered { get; set; }
        public long CancellationFeeMinor { get; set; }
        public bool CompletionRemembered { get; set; }
        public long FinalFareMinor { get; set; }
        public DateTimeOffset UnknownSince { get; set; }
        public long PaymentEpoch { get; init; }
        public long FareMinor { get; init; }
        public (long Epoch, long Version) LastEvent { get; set; }
        public Dictionary<string, (long Epoch, long Version)> LastResult { get; } = [];
        public int NotExecutedInRow { get; set; }
        public long CapturedMinor { get; set; }
        public Dictionary<string, Refund> Refunds { get; } = [];
        public long DebtMinor { get; set; }
        public int LastDebtAttempt { get; set; }
        public string? DebtKey { get; set; }                  // ключ открытой попытки взыскания; null — попытки нет
        public string? DebtPaymentMethod { get; set; }        // карта открытой попытки: повтор после NotExecuted с ней же
        public string? LastDebtPaymentMethod { get; set; }    // карта последней попытки: тот же номер с другой картой — не повтор
        public DateTimeOffset? DebtUnknownSince { get; set; }
        public string? ReviewReason { get; set; }             // причина открытого разбора; null — разбора нет
        public DebtOutcome? LastDebtOutcome { get; set; }
        public Dictionary<string, long> ExtraCaptures { get; } = [];   // номер разбора double_charge → лишнее списание
    }

    private readonly Dictionary<string, Payment> _payments = [];
    private readonly HashSet<Guid> _inbox = [];
    private readonly HashSet<Guid> _resultInbox = [];

    // Эпоха ячейки, в которой работает экземпляр; после promotion резерва — новая.
    public long CellEpoch { get; set; } = 1;
    public Queue<ProviderCommand> Outbox { get; } = new();
    public List<(string Event, string PaymentId)> Published { get; } = [];
    public List<(string PaymentId, string Reason)> ReviewCases { get; } = [];
    public List<(string Key, string Reason)> DeadLetters { get; } = [];
    public List<DebtOutcome> DebtOutcomes { get; } = [];
    public List<RefundedEvent> Refunded { get; } = [];
    public int StaleResults { get; private set; }

    public PaymentState StateOf(string paymentId) => _payments[paymentId].State;
    public long CapturedMinorOf(string paymentId) => _payments[paymentId].CapturedMinor;
    public int NotExecutedInRowOf(string paymentId) => _payments[paymentId].NotExecutedInRow;
    public RefundState? RefundStateOf(string paymentId, string refundId) =>
        _payments[paymentId].Refunds.GetValueOrDefault(refundId)?.State;

    // Заморозка стартует от BookingCreated параллельно с проверкой риска и поиском водителя (решение 19.12).
    // cellEpoch события создания становится эпохой платежа и больше не меняется.
    public void OnBookingCreated(Guid eventId, string paymentId, long? cellEpoch = null, long version = 1,
        long fareMinor = DefaultFareMinor)
    {
        if (!_inbox.Add(eventId)) return;
        var epoch = cellEpoch ?? CellEpoch;
        // Платёж уже создан: копия события создания с новым eventId несёт пару не новее сохранённой.
        // Платёж не создаётся заново, второй hold не отправляется.
        if (_payments.ContainsKey(paymentId) && defect != PaymentsDefect.IgnoreEventVersion) return;
        _payments[paymentId] = new Payment { PaymentEpoch = epoch, FareMinor = fareMinor, LastEvent = (epoch, version) };
        Send(paymentId, "hold", fareMinor);
    }

    // feeMinor — плата за позднюю отмену, которую посчитал Booking по правилам города; 0 — отмена бесплатная.
    public void OnBookingCancelled(Guid eventId, string paymentId, long? cellEpoch = null, long version = 3, long feeMinor = 0)
    {
        if (!AcceptEvent(eventId, paymentId, cellEpoch ?? CellEpoch, version)) return;
        var payment = _payments[paymentId];
        payment.CancelRemembered = true;
        payment.CancellationFeeMinor = feeMinor;
        if (payment.State == PaymentState.Authorized) SettleCancellation(paymentId, payment);
    }

    public void OnTripCompleted(Guid eventId, string paymentId, long? cellEpoch = null, long version = 4, long? fareMinor = null)
    {
        if (!AcceptEvent(eventId, paymentId, cellEpoch ?? CellEpoch, version)) return;
        var payment = _payments[paymentId];
        payment.FinalFareMinor = fareMinor ?? payment.FareMinor;
        if (payment.State == PaymentState.Authorized)
        {
            Capture(paymentId, payment, payment.FinalFareMinor);
            return;
        }
        // После переключения региона реплика Payments может отстать от Booking: hold ещё не подтверждён, его исход
        // неизвестен или уже в разборе. Завершение запоминается, как отмена: поздний ответ по hold доведёт поездку до capture.
        var holdPending = payment.State == PaymentState.Authorizing
                          || payment.State is PaymentState.Unknown or PaymentState.Review && payment.PendingOperation == "hold";
        if (holdPending && defect != PaymentsDefect.ForgetEarlyCompletion) payment.CompletionRemembered = true;
    }

    public void OnRefundRequested(RefundCommand command)
    {
        if (!_inbox.Add(command.EventId) || !_payments.TryGetValue(command.PaymentId, out var payment)) return;
        if (!RefundInitiators.Contains(command.Initiator) && defect != PaymentsDefect.TrustAnyRefundSender)
        {
            DeadLetters.Add((command.RefundId, "refund_sender_not_allowed"));
            return;
        }
        // refundId — последняя часть ключа <paymentId>:refund:<refundId>; схема запрещает в нём двоеточие, и команда,
        // которая всё же его несёт, уходит в DLQ до записи возврата: иначе результат не нашёл бы свой возврат.
        if (!RefundIdValid(command.RefundId) && defect != PaymentsDefect.AllowRefundIdColon)
        {
            DeadLetters.Add((command.RefundId, "refund_id_invalid"));
            return;
        }
        // Идемпотентность по ключу заявки: повтор команды с тем же refundId и новым eventId — тот же возврат.
        var refundId = defect == PaymentsDefect.RefundKeyFromEvent ? command.EventId.ToString() : command.RefundId;
        if (payment.Refunds.ContainsKey(refundId)) return;
        // Возврат по разбору double_charge идёт по строке лишнего списания и предел исходного списания не тратит.
        long extra = 0;
        var line = defect != PaymentsDefect.DuplicateRefundFromFare && payment.ExtraCaptures.TryGetValue(refundId, out extra)
            ? refundId : null;
        var limit = line is null ? payment.CapturedMinor : extra;
        var reserved = payment.Refunds.Values.Where(r => r.State != RefundState.Failed && r.Line == line).Sum(r => r.AmountMinor);
        if (defect != PaymentsDefect.NoRefundAmountCheck
            && (payment.State != PaymentState.Captured || limit - reserved < command.AmountMinor))
        {
            Published.Add(("PaymentRefundFailed", command.PaymentId));   // возвращать нечего или сумма больше списанной
            return;
        }
        var refund = new Refund { AmountMinor = command.AmountMinor, Line = line, DriverRef = command.DriverRef };
        payment.Refunds[refundId] = refund;
        SendRefund(command.PaymentId, payment, refundId, refund);
    }

    public void OnResult(ProviderResult result)
    {
        if (!_payments.TryGetValue(result.PaymentId, out var payment)) return;
        if (defect != PaymentsDefect.NoResultFencing && !AcceptResult(payment, result)) return;
        if (result.Operation == "refund")
        {
            OnRefundResult(payment, result);
            return;
        }
        if (result.Operation == "debt_capture")
        {
            if (payment.State == PaymentState.Review && defect == PaymentsDefect.DropReviewResults) return;
            OnDebtResult(payment, result);
            return;
        }
        if (payment.State == PaymentState.Review)
        {
            if (defect != PaymentsDefect.DropReviewResults) OnReviewResult(payment, result);   // ошибка: разбор поглощает ответ
            return;
        }
        var id = result.PaymentId;
        if (defect == PaymentsDefect.DropLateResults && payment.CancelRemembered && result.Operation == "hold")
            return;                                                     // ошибка: поздний hold после отмены выброшен

        switch (payment.State, result.Operation, result.Outcome)
        {
            case (PaymentState.Authorizing or PaymentState.Unknown, "hold", Outcome.Completed):
                if (payment.CancelRemembered) SettleCancellation(id, payment);
                else
                {
                    Move(payment, PaymentState.Authorized, "PaymentHeld", id);
                    if (payment.CompletionRemembered) Capture(id, payment, payment.FinalFareMinor);   // поездка уже завершена
                }
                break;
            case (PaymentState.Authorizing or PaymentState.Unknown, "hold", Outcome.Declined or Outcome.NotExecuted):
                if (payment.CompletionRemembered) OpenReview(id, payment, "trip_without_hold");
                else Move(payment, PaymentState.Failed, "PaymentHoldFailed", id);
                break;
            case (PaymentState.Authorizing, "hold", Outcome.Unknown) when defect == PaymentsDefect.TimeoutIsDecline:
                Move(payment, PaymentState.Failed, "PaymentHoldFailed", id);   // ошибка: таймаут принят за отказ банка
                break;
            case (PaymentState.Authorizing or PaymentState.CapturePending or PaymentState.ReleasePending, _, Outcome.Unknown):
                payment.PendingOperation = result.Operation;
                payment.State = PaymentState.Unknown;
                payment.UnknownSince = clock.Now;
                break;
            case (PaymentState.Unknown, "capture" or "release", not Outcome.Unknown):
                payment.State = result.Operation == "capture" ? PaymentState.CapturePending : PaymentState.ReleasePending;
                OnOperationResult(payment, result);
                break;
            default:
                OnOperationResult(payment, result);
                break;
        }
        // Остальные сочетания — повтор или поздний результат без нового эффекта: только audit projection.
    }

    private void OnOperationResult(Payment payment, ProviderResult result)
    {
        var id = result.PaymentId;
        switch (payment.State, result.Operation, result.Outcome)
        {
            case (PaymentState.CapturePending, "capture", Outcome.Completed):
                payment.CapturedMinor = payment.PendingAmountMinor;
                Move(payment, PaymentState.Captured, "PaymentCaptured", id);   // итог поездки или плата за отмену
                break;
            case (PaymentState.CapturePending, "capture", Outcome.Declined):
                Published.Add(("PaymentCaptureFailed", id));
                OpenReview(id, payment, "capture_declined");
                break;
            case (PaymentState.CapturePending or PaymentState.ReleasePending, _, Outcome.NotExecuted):
                payment.NotExecutedInRow++;
                if (payment.NotExecutedInRow >= NotExecutedLimit && defect != PaymentsDefect.NoRetryLimit)
                    OpenReview(id, payment, "not_executed_limit");      // шлюз не успевает: деньги решает дежурный Payments
                else
                    Send(id, result.Operation, payment.PendingAmountMinor);   // повтор с тем же ключом и новым сроком
                break;
            case (PaymentState.ReleasePending, "release", Outcome.Completed):
                Move(payment, PaymentState.Released, "PaymentReleased", id);
                break;
            case (PaymentState.ReleasePending, "release", Outcome.Declined)
                when result.Reason == "no_active_hold" && defect != PaymentsDefect.IgnoreNoActiveHold:
                Move(payment, PaymentState.Released, "PaymentReleased", id);   // снимать уже нечего
                break;
            case (PaymentState.ReleasePending, "release", Outcome.Declined):
                OpenReview(id, payment, "release_declined");            // заморозка есть, а снять её провайдер отказал
                break;
            case (PaymentState.Failed, "hold", Outcome.Completed):
                ReviewCases.Add((id, "late_effect"));                   // эффект после отказа: компенсация и разбор
                Published.Add(("PaymentReviewRequired", id));
                Release(id, payment);
                break;
        }
    }

    // Технический разбор не поглощает поздний определённый ответ провайдера по операции разбора. Ответ доводит платёж
    // до согласованного итога и закрывает разбор событием PaymentReviewResolved либо открывает новый разбор со своей
    // причиной, если деньги всё ещё решает дежурный. Unknown разбор не меняет: он открыт ровно потому, что исход неизвестен.
    private void OnReviewResult(Payment payment, ProviderResult result)
    {
        var id = result.PaymentId;
        switch (result.Operation, result.Outcome)
        {
            case ("hold", Outcome.Completed):                           // заморозка есть: дальше обычный путь
                Resolve(payment, id, "held");
                if (payment.CancelRemembered) SettleCancellation(id, payment);
                else
                {
                    Move(payment, PaymentState.Authorized, "PaymentHeld", id);
                    if (payment.CompletionRemembered) Capture(id, payment, payment.FinalFareMinor);
                }
                break;
            case ("hold", Outcome.Declined or Outcome.NotExecuted):
                if (payment.CompletionRemembered) OpenReview(id, payment, "trip_without_hold");   // поездка была, денег нет
                else
                {
                    Move(payment, PaymentState.Failed, "PaymentHoldFailed", id);
                    Resolve(payment, id, "hold_failed");
                }
                break;
            case ("capture", Outcome.Completed):
                payment.CapturedMinor = payment.PendingAmountMinor;
                Move(payment, PaymentState.Captured, "PaymentCaptured", id);
                Resolve(payment, id, "captured");
                break;
            case ("capture", Outcome.Declined):
                Published.Add(("PaymentCaptureFailed", id));
                OpenReview(id, payment, "capture_declined");            // долг или убыток по порогу города
                break;
            case ("capture", Outcome.NotExecuted):
                OpenReview(id, payment, "capture_not_executed");        // списания не было: долг или убыток по порогу
                break;
            case ("release", Outcome.Completed):
            case ("release", Outcome.Declined) when result.Reason == "no_active_hold":
                Move(payment, PaymentState.Released, "PaymentReleased", id);
                Resolve(payment, id, "released");
                break;
            case ("release", Outcome.Declined):
                OpenReview(id, payment, "release_declined");
                break;
            case ("release", Outcome.NotExecuted):
                OpenReview(id, payment, "release_not_executed");        // заморозка на месте: снять вручную или ждать срока
                break;
            case (_, Outcome.Unknown):
                break;                                                  // исход всё ещё неизвестен, status продолжается
        }
    }

    private void Resolve(Payment payment, string id, string decision)
    {
        payment.ReviewReason = null;
        Published.Add(($"PaymentReviewResolved({decision})", id));
    }

    // PaymentRefunded несёт refundId, сумму и водителя из команды, если поддержка подтвердила его вину.
    private void PublishRefunded(string paymentId, string refundId, Refund refund)
    {
        Published.Add(("PaymentRefunded", paymentId));
        Refunded.Add(new RefundedEvent(Guid.NewGuid(), paymentId, refundId, refund.AmountMinor, refund.DriverRef));
    }

    private void OnRefundResult(Payment payment, ProviderResult result)
    {
        var refundId = result.IdempotencyKey[(result.IdempotencyKey.LastIndexOf(':') + 1)..];
        if (!payment.Refunds.TryGetValue(refundId, out var refund)) return;
        if (refund.State == RefundState.Review && defect == PaymentsDefect.ForgetRefundLateResult) return;   // ошибка
        switch (refund.State, result.Outcome)
        {
            case (RefundState.Pending or RefundState.Unknown, Outcome.Completed):
                refund.State = RefundState.Refunded;
                PublishRefunded(result.PaymentId, refundId, refund);
                if (refund.Line is not null) Published.Add(("PaymentReviewResolved(refunded)", result.PaymentId));
                break;
            // Поздний исход закрывает разбор unknown_timeout, а у возврата по строке double_charge — и сам разбор
            // double_charge: каждый своим PaymentReviewResolved со своим caseId.
            case (RefundState.Review, Outcome.Completed):
                refund.State = RefundState.Refunded;
                PublishRefunded(result.PaymentId, refundId, refund);
                Published.Add(("PaymentReviewResolved(refunded)", result.PaymentId));
                if (refund.Line is not null) Published.Add(("PaymentReviewResolved(refunded)", result.PaymentId));
                break;
            case (RefundState.Review, Outcome.Declined or Outcome.NotExecuted):
                refund.State = RefundState.Failed;                     // денег не вернули: заявку дальше решает поддержка
                Published.Add(("PaymentRefundFailed", result.PaymentId));
                Published.Add(("PaymentReviewResolved(refund_failed)", result.PaymentId));
                if (refund.Line is not null) Published.Add(("PaymentReviewResolved(refund_failed)", result.PaymentId));
                break;
            case (RefundState.Review, Outcome.Unknown):
                break;                                                 // разбор unknown_timeout уже открыт, status продолжается
            case (RefundState.Pending or RefundState.Unknown, Outcome.Declined):
                refund.State = RefundState.Failed;                     // поддержка сообщает пассажиру и решает дальше
                Published.Add(("PaymentRefundFailed", result.PaymentId));
                if (refund.Line is not null) Published.Add(("PaymentReviewResolved(refund_failed)", result.PaymentId));
                break;
            case (RefundState.Pending or RefundState.Unknown, Outcome.NotExecuted):
                refund.NotExecutedInRow++;
                if (refund.NotExecutedInRow >= NotExecutedLimit && defect != PaymentsDefect.NoRetryLimit)
                {
                    refund.State = RefundState.Failed;
                    Published.Add(("PaymentRefundFailed", result.PaymentId));
                    if (refund.Line is not null) Published.Add(("PaymentReviewResolved(refund_failed)", result.PaymentId));
                }
                else SendRefund(result.PaymentId, payment, refundId, refund);
                break;
            case (RefundState.Pending, Outcome.Unknown):
                refund.State = RefundState.Unknown;                    // не отказ: status по тому же ключу
                refund.UnknownSince = clock.Now;
                break;
        }
    }

    // Разбор отказа списания закрывает дежурный Payments по порогу суммы города. debt — долг пассажира: Booking не
    // принимает его новые заказы, пока долг не взыскан; written_off — убыток платформы.
    // Разбор неизвестного исхода (unknown_timeout) решением не закрывается: исход внешней операции знает только
    // провайдер. Дежурный вносит его ответ в журнал шлюза, и результат идёт по таблице поздних ответов, как status.
    public void ResolveReview(string paymentId, string decision)
    {
        var payment = _payments[paymentId];
        if (payment.State != PaymentState.Review) return;
        if (payment.ReviewReason == "unknown_timeout" && defect != PaymentsDefect.OperatorClosesUnknown) return;
        var reconciled = payment.ReviewReason == "reconciliation_mismatch";   // строка учёта уже приведена к отчёту
        var debtAttempt = payment.DebtKey is not null;
        payment.DebtKey = null;
        payment.ReviewReason = null;
        // Сумма несостоявшегося списания: у capture — его сумма, то есть итог поездки или плата за позднюю отмену;
        // у поездки без заморозки — итог поездки. Долг и ручное «списано» берут её, а не тариф заказа.
        var unpaid = payment.PendingOperation == "capture" && defect != PaymentsDefect.DebtFromFare
            ? payment.PendingAmountMinor
            : payment.FinalFareMinor > 0 ? payment.FinalFareMinor : payment.FareMinor;   // ошибка в DebtFromFare: тариф
        if (decision == "debt" && payment.DebtMinor == 0) payment.DebtMinor = unpaid;
        if (decision == "captured" && !reconciled) payment.CapturedMinor += debtAttempt ? payment.DebtMinor : unpaid;
        // Сверка вернула платёж в долг: исход последней попытки (ошибочно внесённое «списано») больше не её итог. Тот же
        // номер, в том числе с той же картой, получает debt_attempt_stale с последним номером, и Booking нумерует дальше.
        if (decision == "debt" && reconciled)
        {
            payment.LastDebtOutcome = null;
            payment.LastDebtPaymentMethod = null;
        }
        var next = decision switch
        {
            "debt" => PaymentState.Debt,
            "captured" => PaymentState.Captured,
            "released" => PaymentState.Released,
            _ => PaymentState.WrittenOff,
        };
        Move(payment, next, $"PaymentReviewResolved({decision})", paymentId);
    }

    // Сверка с отчётом провайдера нашла второе списание по платежу: отдельная строка учёта и разбор double_charge,
    // по которому правило Support Service отправляет возврат с refundId = номер разбора.
    public void OnDuplicateCaptureFound(string paymentId, string caseId, long amountMinor)
    {
        if (!_payments[paymentId].ExtraCaptures.TryAdd(caseId, amountMinor)) return;
        ReviewCases.Add((paymentId, "double_charge"));
        Published.Add(("PaymentReviewRequired(double_charge)", paymentId));
    }

    // Сверка нашла, что ответ по списанию, внесённый дежурным в журнал шлюза, расходится с отчётом провайдера. Саму сверку
    // модель не проводит: её находку подаёт сценарий, как у OnDuplicateCaptureFound. Строка учёта приводится к отчёту,
    // платёж из DEBT без открытой попытки, WRITTEN_OFF или CAPTURED уходит в разбор reconciliation_mismatch.
    public void OnReconciliationMismatch(string paymentId, long providerCapturedMinor)
    {
        var payment = _payments[paymentId];
        if (payment.State is not (PaymentState.Debt or PaymentState.WrittenOff or PaymentState.Captured)
            || payment.DebtKey is not null) return;
        payment.CapturedMinor = providerCapturedMinor;
        OpenReview(paymentId, payment, "reconciliation_mismatch");
    }

    // Взыскание долга начинает только пассажир: оплата в приложении картой на выбор, повторов по расписанию нет.
    // Заморозки уже нет, поэтому это новое списание, и у каждой попытки свой ключ: прежний ключ вернул бы из журнала
    // шлюза прежний отказ. Новая попытка не начинается, пока исход открытой не выяснен; повтор той же попытки
    // (тот же номер, новый eventId) второго списания не создаёт.
    // Запрос, который исполнять нельзя, получает ответ, а не тишину: попытка открыта — debt_attempt_in_progress,
    // номер уже был — debt_attempt_stale с последним известным номером. Та же попытка (номер и карта последней),
    // доставленная повторно, ответа не требует: исход открытой придёт сам, исход закрытой публикуется ещё раз.
    // Тот же номер с другой картой — не повтор, а номер, выданный заново после переключения региона: stale.
    public bool OnDebtPaymentRequested(DebtPaymentCommand command)
    {
        if (!_inbox.Add(command.EventId) || !_payments.TryGetValue(command.PaymentId, out var payment)) return false;
        if (defect != PaymentsDefect.DebtAttemptGuardsOff)
        {
            if (command.Attempt == payment.LastDebtAttempt && command.PaymentMethod == payment.LastDebtPaymentMethod)
            {
                if (payment.DebtKey is null && payment.LastDebtOutcome is { } last) PublishDebt(last with { EventId = Guid.NewGuid() });
                return false;
            }
            if (payment.DebtKey is not null || payment.State == PaymentState.Review)
            {
                PublishDebt(new DebtOutcome(Guid.NewGuid(), command.PaymentId, "PaymentCaptureFailed", "debt_attempt_in_progress", command.Attempt));
                return false;
            }
            if (command.Attempt <= payment.LastDebtAttempt)
            {
                PublishDebt(new DebtOutcome(Guid.NewGuid(), command.PaymentId, "PaymentCaptureFailed", "debt_attempt_stale", payment.LastDebtAttempt));
                return false;
            }
        }
        if (payment.State != PaymentState.Debt) return false;
        payment.LastDebtAttempt = command.Attempt;
        payment.DebtKey = defect == PaymentsDefect.DebtReusesKey
            ? $"{command.PaymentId}:debt"                                // ошибка: один ключ на все попытки
            : $"{command.PaymentId}:debt:{command.Attempt}";
        payment.DebtPaymentMethod = payment.LastDebtPaymentMethod = command.PaymentMethod;
        payment.NotExecutedInRow = 0;
        Send(command.PaymentId, "debt_capture", payment.DebtMinor, payment.DebtKey, command.PaymentMethod);
        return true;
    }

    // Ответ по открытой попытке; точный ключ попытки уже сверен в AcceptResult. Попытка в разборе unknown_timeout
    // закрывается поздним определённым ответом тем же порядком и ещё событием PaymentReviewResolved.
    private void OnDebtResult(Payment payment, ProviderResult result)
    {
        var inReview = payment.State == PaymentState.Review;
        if (!inReview && payment.State != PaymentState.Debt && defect != PaymentsDefect.DebtLooseKey) return;
        switch (result.Outcome)
        {
            case Outcome.Completed:
                CloseDebtAttempt(payment);
                payment.CapturedMinor += payment.DebtMinor;
                payment.State = PaymentState.Captured;
                PublishDebt(payment.LastDebtOutcome = new DebtOutcome(Guid.NewGuid(), result.PaymentId, "PaymentCaptured",
                    "debt_collected", payment.LastDebtAttempt));
                if (inReview) Resolve(payment, result.PaymentId, "captured");
                break;
            case Outcome.NotExecuted when !inReview && payment.NotExecutedInRow + 1 < NotExecutedLimit:
                // Списания по попытке не было: повтор той же попытки с тем же ключом, той же картой и новым сроком.
                payment.NotExecutedInRow++;
                var key = defect == PaymentsDefect.DebtRetryGenericKey ? null : payment.DebtKey;   // ошибка: общий ключ
                Send(result.PaymentId, "debt_capture", payment.DebtMinor, key, payment.DebtPaymentMethod);
                break;
            case Outcome.Declined or Outcome.NotExecuted:
                CloseDebtAttempt(payment);                             // долг остаётся; пассажир может выбрать другую карту
                payment.State = PaymentState.Debt;
                PublishDebt(payment.LastDebtOutcome = new DebtOutcome(Guid.NewGuid(), result.PaymentId, "PaymentCaptureFailed",
                    "debt_collection", payment.LastDebtAttempt));
                if (inReview) Resolve(payment, result.PaymentId, "debt");
                break;
            case Outcome.Unknown when !inReview:
                payment.DebtUnknownSince ??= clock.Now;                // попытка остаётся открытой, шлюз повторяет status
                break;
        }
    }

    private static void CloseDebtAttempt(Payment payment)
    {
        payment.DebtKey = null;
        payment.DebtPaymentMethod = null;
        payment.DebtUnknownSince = null;
    }

    private void PublishDebt(DebtOutcome outcome)
    {
        DebtOutcomes.Add(outcome);
        Published.Add(($"{outcome.Event}({outcome.Reason})", outcome.PaymentId));
    }

    // Результат шлюза применяется в одной транзакции с inbox, если: eventId новый; ключ и операция совпадают
    // с операцией платежа; paymentEpoch равен эпохе платежа; результат отвечает текущей попытке команды
    // (её executeBefore) и его пара (cellEpoch, aggregateVersion) больше последней применённой по этому ключу.
    private bool AcceptResult(Payment payment, ProviderResult result)
    {
        if (!_resultInbox.Add(result.EventId)) return false;            // повтор того же события
        var looseDebt = result.Operation == "debt_capture" && defect == PaymentsDefect.DebtLooseKey;
        if (result.Operation == "debt_capture" && !looseDebt && PastDebtAttempt(payment, result.PaymentId, result.IdempotencyKey))
        {
            StaleResults++;                                             // ответ закрытой попытки: её исход уже применён
            return false;
        }
        // Ответ по ключу, исход которого уже применён, — копия из журнала шлюза или из зеркала после переключения. Он
        // устарел, если его пара не новее применённой или операция уже не текущая (hold, когда платёж ждёт capture).
        // Это не нарушение конверта: в DLQ он не идёт и алерт не поднимает.
        var pair = (result.CellEpoch, result.AggregateVersion);
        if (payment.LastResult.TryGetValue(result.IdempotencyKey, out var applied)
            && (pair.CompareTo(applied) <= 0
                || result.Operation is not ("refund" or "debt_capture") && result.Operation != payment.PendingOperation))
        {
            StaleResults++;
            return false;
        }
        // Ответ по долгу принимается только с точным ключом открытой попытки: чужой номер попытки или ответ, пока
        // платёж ждёт обычный capture, уходит в DLQ до изменения ledger.
        var keyMatches = result.Operation switch
        {
            "refund" => result.IdempotencyKey.StartsWith($"{result.PaymentId}:refund:"),
            "debt_capture" when looseDebt => result.IdempotencyKey.StartsWith($"{result.PaymentId}:debt"),   // ошибка
            "debt_capture" => payment.DebtKey is { } open && result.IdempotencyKey == open,
            _ => result.IdempotencyKey == $"{result.PaymentId}:{result.Operation}",
        };
        var operationMatches = result.Operation == "refund" || looseDebt || result.Operation == payment.PendingOperation;
        if (defect != PaymentsDefect.TrustResultEnvelope
            && (!keyMatches || !operationMatches || result.PaymentEpoch != payment.PaymentEpoch))
        {
            DeadLetters.Add((result.IdempotencyKey, "result_envelope_mismatch"));
            return false;
        }
        DateTimeOffset? current = result.Operation == "refund"
            ? payment.Refunds.GetValueOrDefault(result.IdempotencyKey[(result.IdempotencyKey.LastIndexOf(':') + 1)..])?.ExecuteBefore
            : payment.PendingOperation == result.Operation ? payment.PendingExecuteBefore : null;
        if (current is { } deadline && result.ExecuteBefore < deadline)
        {
            StaleResults++;                                             // ответ на прошлую попытку или старая версия
            return false;
        }
        payment.LastResult[result.IdempotencyKey] = pair;
        return true;
    }

    // Неопределённый исход сверх срока уходит в разбор дежурному Payments: hold, release и refund — через час,
    // capture — через сутки. Это техническая сверка со шлюзом; решения о возврате дежурный не принимает.
    public void ReviewOverdueUnknowns()
    {
        foreach (var (id, payment) in _payments)
        {
            if (payment.State == PaymentState.Unknown && clock.Now - payment.UnknownSince >= UnknownLimitFor(payment.PendingOperation))
                OpenReview(id, payment, "unknown_timeout");
            if (payment.State == PaymentState.Debt && payment.DebtKey is not null && payment.DebtUnknownSince is { } since
                && clock.Now - since >= PassengerMoneyUnknownLimit && defect != PaymentsDefect.DebtUnknownForever)
            {
                payment.DebtUnknownSince = null;
                OpenReview(id, payment, "unknown_timeout");             // попытка открыта до решения дежурного
            }
            foreach (var refund in payment.Refunds.Values.Where(r => r.State == RefundState.Unknown))
                if (clock.Now - refund.UnknownSince >= PassengerMoneyUnknownLimit)
                {
                    refund.State = RefundState.Review;
                    ReviewCases.Add((id, "unknown_timeout"));
                    Published.Add(("PaymentReviewRequired", id));
                }
        }
    }

    private static TimeSpan UnknownLimitFor(string? operation) =>
        operation == "capture" ? CaptureUnknownLimit : PassengerMoneyUnknownLimit;

    // Ключ прошлой попытки этого платежа: <paymentId>:debt:<n>, n не больше последнего номера и попытка не открыта.
    private static bool PastDebtAttempt(Payment payment, string paymentId, string key)
    {
        var prefix = $"{paymentId}:debt:";
        return key != payment.DebtKey && key.StartsWith(prefix)
               && int.TryParse(key[prefix.Length..], out var attempt) && attempt >= 1 && attempt <= payment.LastDebtAttempt;
    }

    // Как в схеме RefundRequested: латиница, цифры, точка, дефис и подчёркивание, без двоеточия.
    private static bool RefundIdValid(string refundId) =>
        refundId.Length is >= 1 and <= 64 && refundId.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    // Повторная причина того же открытого разбора нового события не даёт.
    private void OpenReview(string id, Payment payment, string reason)
    {
        if (defect == PaymentsDefect.NoReview)
        {
            if (reason == "capture_declined") payment.State = PaymentState.Failed;  // ошибка: отказ закрыт без разбора
            return;
        }
        if (payment.State == PaymentState.Review && payment.ReviewReason == reason) return;
        payment.State = PaymentState.Review;
        payment.ReviewReason = reason;
        ReviewCases.Add((id, reason));
        Published.Add(("PaymentReviewRequired", id));
    }

    // Отмена до начала поездки: без платы — release всей заморозки; поздняя отмена — capture только платы,
    // остаток заморозки провайдер освобождает при частичном списании.
    private void SettleCancellation(string id, Payment payment)
    {
        if (payment.CancellationFeeMinor <= 0)
        {
            Release(id, payment);
            return;
        }
        var amount = defect == PaymentsDefect.CaptureWholeHoldOnCancel ? payment.FareMinor : payment.CancellationFeeMinor;
        Capture(id, payment, amount);
    }

    private void Capture(string id, Payment payment, long amountMinor)
    {
        payment.State = PaymentState.CapturePending;
        payment.NotExecutedInRow = 0;
        Send(id, "capture", amountMinor);
    }

    private void Release(string id, Payment payment)
    {
        payment.State = PaymentState.ReleasePending;
        payment.NotExecutedInRow = 0;
        Send(id, "release", 0);
    }

    private bool AcceptEvent(Guid eventId, string paymentId, long cellEpoch, long version)
    {
        if (!_inbox.Add(eventId) || !_payments.TryGetValue(paymentId, out var payment)) return false;
        // Событие Booking со старой парой (cellEpoch, aggregateVersion) и новым eventId не меняет платёж.
        if (defect != PaymentsDefect.IgnoreEventVersion && (cellEpoch, version).CompareTo(payment.LastEvent) <= 0) return false;
        payment.LastEvent = (cellEpoch, version);
        return true;
    }

    private void Move(Payment payment, PaymentState state, string published, string id)
    {
        payment.State = state;
        Published.Add((published, id));
    }

    private void Send(string id, string operation, long amountMinor, string? key = null, string? paymentMethod = null)
    {
        var payment = _payments[id];
        var command = new ProviderCommand(
            id, operation, key ?? $"{id}:{operation}", clock.Now + CommandTimeout, CellEpoch, payment.PaymentEpoch, amountMinor)
        {
            PaymentMethod = paymentMethod,
        };
        payment.PendingOperation = operation;
        payment.PendingExecuteBefore = command.ExecuteBefore;
        payment.PendingAmountMinor = amountMinor;
        Outbox.Enqueue(command);
    }

    private void SendRefund(string id, Payment payment, string refundId, Refund refund)
    {
        var command = new ProviderCommand(id, "refund", $"{id}:refund:{refundId}", clock.Now + CommandTimeout, CellEpoch,
            payment.PaymentEpoch, refund.AmountMinor);
        refund.ExecuteBefore = command.ExecuteBefore;
        Outbox.Enqueue(command);
    }
}
