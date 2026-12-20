namespace GoFuture.Poc;

// Каждый сценарий получает флаг guarded: true — защита включена, false — та же история без одной защиты.
static class Scenarios
{
    private const string Gateway = "Платёжный шлюз и executeBefore";
    private const string Saga = "Сага поездки, отмена и возврат";
    private const string Payouts = "Выплаты водителям";
    private const string Cells = "Ячейки и переключение";
    private const string Maps = "Maps Integration";
    private const string Tenants = "Изоляция партнёров";
    private const string Data = "Версии событий и миграция";

    public static List<Scenario> All(DateTimeOffset start) =>
    [
        new(Gateway, "bank-retry", "повтор команды после внешнего эффекта: журнал и status вместо второго вызова", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble();
            var gateway = new BankIntegration(provider, clock, guarded ? GatewayDefect.None : GatewayDefect.NoJournal)
            {
                CrashAfterExternalCall = true,
            };
            var hold = new ProviderCommand("pay-1", "hold", "pay-1:hold", clock.Now.AddSeconds(60), 1, 1);
            gateway.Handle(hold);                      // провайдер заморозил деньги, шлюз упал до публикации результата
            gateway.CrashAfterExternalCall = false;
            clock.Advance(TimeSpan.FromSeconds(5));
            var result = gateway.Handle(hold);         // offset не зафиксирован, Kafka доставила команду повторно
            return provider.Effects == 1 && result is { Outcome: Outcome.Completed, ResolvedBy: "status" };
        }),

        new(Gateway, "unknown-not-decline", "UNKNOWN не считается отказом банка: ложный PaymentHoldFailed не публикуется", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble { Network = Network.LoseResponse };
            var gateway = new BankIntegration(provider, clock);
            var payments = new Payments(clock, guarded ? PaymentsDefect.None : PaymentsDefect.TimeoutIsDecline);
            payments.OnBookingCreated(Guid.NewGuid(), "pay-2");
            Pump(payments, gateway);                   // деньги заморожены, ответ потерян по таймауту
            clock.Advance(TimeSpan.FromSeconds(5));
            payments.OnBookingCancelled(Guid.NewGuid(), "pay-2");
            provider.Network = Network.Ok;
            PumpRetries(payments, gateway);            // шлюз повторяет status по тому же ключу
            return payments.StateOf("pay-2") == PaymentState.Released
                   && !provider.HasActiveHold("pay-2")
                   && !payments.Published.Contains(("PaymentHoldFailed", "pay-2"));
        }),

        new(Gateway, "late-effect", "поздний эффект после executeBefore: status находит заморозку, Payments её снимает", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble { Network = Network.LoseResponse };
            var gateway = new BankIntegration(provider, clock, guarded ? GatewayDefect.None : GatewayDefect.TrustLocalDeadline);
            var payments = new Payments(clock);
            payments.OnBookingCreated(Guid.NewGuid(), "pay-3");
            Pump(payments, gateway);                   // эффект у провайдера есть, ответ потерян
            clock.Advance(TimeSpan.FromSeconds(61));   // срок hold истёк
            payments.OnBookingCancelled(Guid.NewGuid(), "pay-3");
            provider.Network = Network.Ok;
            PumpRetries(payments, gateway);
            return payments.StateOf("pay-3") == PaymentState.Released && !provider.HasActiveHold("pay-3");
        }),

        new(Gateway, "no-effect", "отсутствие эффекта: после срока новый вызов не начинается, NOT_FOUND даёт NotExecuted", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble { Network = Network.DropRequest };
            var gateway = new BankIntegration(provider, clock, guarded ? GatewayDefect.None : GatewayDefect.IgnoreDeadline);
            var payments = new Payments(clock);
            payments.OnBookingCreated(Guid.NewGuid(), "pay-4");
            Pump(payments, gateway);                   // запрос не дошёл до провайдера
            clock.Advance(TimeSpan.FromSeconds(61));
            payments.OnBookingCancelled(Guid.NewGuid(), "pay-4");
            provider.Network = Network.Ok;
            PumpRetries(payments, gateway);
            return provider.Effects == 0 && payments.StateOf("pay-4") == PaymentState.Failed;
        }),

        new(Gateway, "status-unavailable", "status недоступен после срока: Unknown и повтор, а не ложный NotExecuted", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble { Network = Network.LoseResponse };
            var gateway = new BankIntegration(provider, clock, guarded ? GatewayDefect.None : GatewayDefect.StatusTimeoutIsNotFound);
            var payments = new Payments(clock);
            payments.OnBookingCreated(Guid.NewGuid(), "pay-5");
            Pump(payments, gateway);
            clock.Advance(TimeSpan.FromSeconds(61));
            payments.OnBookingCancelled(Guid.NewGuid(), "pay-5");
            provider.Network = Network.Ok;
            provider.StatusAvailable = false;
            PumpRetries(payments, gateway);            // status не отвечает
            clock.Advance(TimeSpan.FromMinutes(5));
            provider.StatusAvailable = true;
            PumpRetries(payments, gateway);            // следующая попытка status
            return payments.StateOf("pay-5") == PaymentState.Released && !provider.HasActiveHold("pay-5");
        }),

        new(Gateway, "old-epoch-key", "неизвестный ключ прошлой эпохи после переключения: сначала status, второго эффекта нет", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble();
            var oldSite = new BankIntegration(provider, clock) { CrashAfterExternalCall = true };
            var hold = new ProviderCommand("pay-6", "hold", "pay-6:hold", clock.Now.AddSeconds(60), 1, 1);
            oldSite.Handle(hold);                      // бывшая площадка заморозила деньги и пропала вместе с журналом
            clock.Advance(TimeSpan.FromSeconds(20));
            var defect = guarded ? GatewayDefect.None : GatewayDefect.TrustJournalAfterPromotion;
            var backup = new BankIntegration(provider, clock, defect) { CellEpoch = 2 };
            var result = backup.Handle(hold);          // резерв получил ту же команду, его журнал пуст
            return provider.Effects == 1 && result is { Outcome: Outcome.Completed, ResolvedBy: "status" };
        }),

        new(Gateway, "payment-epoch-missing", "команда по платежу без paymentEpoch уходит в DLQ: шлюз не считает заказ заказом текущей эпохи", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble();
            new BankIntegration(provider, clock).Handle(new ProviderCommand("pay-7", "hold", "pay-7:hold", clock.Now.AddSeconds(60), 1, 1));
            clock.Advance(TimeSpan.FromSeconds(20));   // бывшая площадка заморозила деньги; журнал и реплика не доехали
            var defect = guarded ? GatewayDefect.None : GatewayDefect.MissingEpochIsCurrent;
            var backup = new BankIntegration(provider, clock, defect) { CellEpoch = 2 };
            var withoutEpoch = new ProviderCommand("pay-7", "hold", "pay-7:hold", clock.Now.AddSeconds(60), 2, PaymentEpoch: null);
            var result = backup.Handle(withoutEpoch);  // издатель прислал команду без обязательного поля
            return result is null && provider.Effects == 1
                   && backup.DeadLetters.Contains(("pay-7:hold", "payment_epoch_missing"));
        }),

        new(Gateway, "result-envelope", "результат с чужим ключом или чужой эпохой платежа уходит в DLQ и не меняет платёж; результат выплаты с эпохой платежа — тоже; копия уже применённого результата — устаревшая, не DLQ, в том числе по операции, которая ещё текущая", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble();
            var gateway = new BankIntegration(provider, clock);
            var payments = new Payments(clock, guarded ? PaymentsDefect.None : PaymentsDefect.TrustResultEnvelope);
            payments.OnBookingCreated(Guid.NewGuid(), "pay-39");
            var genuine = gateway.Handle(payments.Outbox.Dequeue())!;   // настоящий результат hold ещё в пути
            payments.OnResult(genuine with { EventId = Guid.NewGuid(), IdempotencyKey = "pay-40:hold", Outcome = Outcome.Declined });
            payments.OnResult(genuine with { EventId = Guid.NewGuid(), PaymentEpoch = 7, Outcome = Outcome.Declined });
            var untouched = payments.StateOf("pay-39") == PaymentState.Authorizing;
            payments.OnResult(genuine);
            payments.OnTripCompleted(Guid.NewGuid(), "pay-39");   // платёж ждёт capture
            var staleBefore = payments.StaleResults;
            payments.OnResult(genuine with { EventId = Guid.NewGuid() });   // копия применённого hold из журнала или зеркала
            payments.OnResult(genuine with { EventId = Guid.NewGuid(), AggregateVersion = 2 });   // повтор ответа по hold новой версией
            var copyIsStale = payments.StaleResults == staleBefore + 2;
            // Копия по операции, которая всё ещё текущая: списание отклонено, платёж в разборе по этому же capture.
            var reviewProvider = new ProviderDouble();
            var reviewGateway = new BankIntegration(reviewProvider, clock);
            var review = new Payments(clock, guarded ? PaymentsDefect.None : PaymentsDefect.TrustResultEnvelope);
            review.OnBookingCreated(Guid.NewGuid(), "pay-39b");
            Pump(review, reviewGateway);               // PaymentHeld
            reviewProvider.DeclinedOperations.Add("capture");
            review.OnTripCompleted(Guid.NewGuid(), "pay-39b");
            var declined = reviewGateway.Handle(review.Outbox.Dequeue())!;
            review.OnResult(declined);                 // разбор capture_declined, capture остаётся текущей операцией
            review.OnResult(declined with { EventId = Guid.NewGuid() });   // копия той же версии из зеркала
            var currentCopyIsStale = review.StaleResults == 1
                                     && review.Published.Count(p => p == ("PaymentCaptureFailed", "pay-39b")) == 1;
            var payouts = new PayoutLedger(clock, waitForReconciliation: true);
            payouts.Accrue("drv-39", 20_000);
            payouts.Pay("drv-39", "2026-12-19");
            var payout = payouts.Due().Single();
            payouts.OnResult(new ProviderResult(payout.PaymentId, "payout", payout.IdempotencyKey, Outcome.Declined, "call", null)
            {
                PaymentEpoch = 3,                      // у выплаты эпохи платежа нет: результат чужой
            });
            return untouched && copyIsStale && currentCopyIsStale && payments.StateOf("pay-39") == PaymentState.CapturePending
                   && payments.DeadLetters.Count(letter => letter.Reason == "result_envelope_mismatch") == 2
                   && payouts.State(payout.PaymentId) == PayoutState.Due
                   && payouts.DeadLetters.Contains((payout.IdempotencyKey, "result_envelope_mismatch"));
        }),

        new(Gateway, "status-needs-lease", "status — тоже внешний вызов: площадка без lease не спрашивает провайдера ни в плановом повторе, ни по повторной команде", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble { Network = Network.LoseResponse };
            var leaseHeld = true;
            var gateway = new BankIntegration(provider, clock, guarded ? GatewayDefect.None : GatewayDefect.StatusWithoutLease)
            {
                Lease = () => leaseHeld,
            };
            var hold = new ProviderCommand("pay-41", "hold", "pay-41:hold", clock.Now.AddSeconds(60), 1, 1, Payments.DefaultFareMinor);
            gateway.Handle(hold);                      // эффект есть, ответ потерян: ключ в журнале без результата
            leaseHeld = false;                         // площадка потеряла lease
            clock.Advance(TimeSpan.FromSeconds(31));
            var retried = gateway.RetryUnknown();      // плановый повтор status
            var redelivered = gateway.Handle(hold);    // Kafka доставила команду повторно
            return provider.StatusCalls == 0 && retried.Count == 0 && redelivered is null && gateway.Fenced == 2;
        }),

        new(Saga, "quote-expired", "истёкшая котировка не создаёт заказ со старой ценой", guarded =>
        {
            var clock = new ManualClock(start);
            var api = new BookingApi(clock, checkQuoteExpiry: guarded);
            var quote = new Quote("quote-7", 45_000, clock.Now.AddMinutes(2));
            clock.Advance(TimeSpan.FromMinutes(3));
            return api.Create("trip-7", quote) == "409 quote_expired" && api.Published.Count == 0;
        }),

        new(Saga, "confirm-after-hold", "заморозка идёт параллельно с поиском водителя: без PaymentHeld заказ не подтверждается и поездка не начинается", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble { Network = Network.LoseResponse };
            var gateway = new BankIntegration(provider, clock);
            var payments = new Payments(clock);
            var booking = new BookingSaga(clock, confirmNeedsHold: guarded);
            payments.OnBookingCreated(Guid.NewGuid(), "pay-20");   // hold стартует от BookingCreated
            Pump(payments, gateway);                   // ответ провайдера потерян: исход hold неизвестен
            booking.OnFraudPassed();
            booking.OnDriverAssigned();
            var startWithoutHold = booking.StartTrip();
            provider.Network = Network.Ok;
            PumpRetries(payments, gateway);            // status: заморозка есть, PaymentHeld
            if (payments.Published.Contains(("PaymentHeld", "pay-20"))) booking.OnPaymentHeld();
            return startWithoutHold == "409 not_confirmed" && booking.Status == "CONFIRMED" && booking.StartTrip() == "200";
        }),

        new(Saga, "driver-cancelled", "водитель отказался после назначения, замены нет: отмена и снятие заморозки", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble();
            var gateway = new BankIntegration(provider, clock);
            var payments = new Payments(clock);
            var booking = new BookingSaga(clock, cancelWhenDriverLost: guarded);
            payments.OnBookingCreated(Guid.NewGuid(), "pay-8");
            Pump(payments, gateway);                   // PaymentHeld
            booking.OnFraudPassed();
            booking.OnDriverAssigned();
            booking.OnPaymentHeld();                   // BookingConfirmed: риск, водитель и деньги готовы
            booking.OnDriverAssignmentCancelled();     // водитель отказался
            clock.Advance(TimeSpan.FromMinutes(3));
            booking.OnDriverNotFound();                // замена не найдена до reassignDeadline
            foreach (var _ in booking.Published.Where(published => published.Event == "BookingCancelled"))
                payments.OnBookingCancelled(Guid.NewGuid(), "pay-8");
            Pump(payments, gateway);
            return booking.Published.Contains(("BookingCancelled", "driver_cancelled")) && !provider.HasActiveHold("pay-8");
        }),

        new(Saga, "late-hold", "поздний hold после отмены по payment_timeout: Payments снимает заморозку", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble();
            var gateway = new BankIntegration(provider, clock);
            var payments = new Payments(clock, guarded ? PaymentsDefect.None : PaymentsDefect.DropLateResults);
            payments.OnBookingCreated(Guid.NewGuid(), "pay-9");
            var delayed = gateway.Handle(payments.Outbox.Dequeue())!;   // результат hold задержался в партиции
            payments.OnBookingCancelled(Guid.NewGuid(), "pay-9");      // Booking отменил заказ по payment_timeout
            payments.OnResult(delayed);
            Pump(payments, gateway);
            return payments.StateOf("pay-9") == PaymentState.Released && !provider.HasActiveHold("pay-9");
        }),

        new(Saga, "repeat-release", "повтор компенсации: один release у провайдера и одно событие PaymentReleased", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble();
            var gateway = new BankIntegration(provider, clock, guarded ? GatewayDefect.None : GatewayDefect.NoJournal);
            var payments = new Payments(clock);
            payments.OnBookingCreated(Guid.NewGuid(), "pay-10");
            Pump(payments, gateway);
            var cancelled = Guid.NewGuid();
            payments.OnBookingCancelled(cancelled, "pay-10");
            payments.OnBookingCancelled(cancelled, "pay-10");          // повторная доставка того же BookingCancelled
            var release = payments.Outbox.Dequeue();
            payments.OnResult(gateway.Handle(release)!);
            payments.OnResult(gateway.Handle(release)!);               // Kafka повторно доставила команду release
            return provider.CallsFor("pay-10:release") == 1
                   && payments.Published.Count(published => published.Event == "PaymentReleased") == 1
                   && payments.Outbox.Count == 0;
        }),

        new(Saga, "capture-review", "отказ списания и UNKNOWN сверх срока уходят в разбор: hold — через час, capture — через сутки", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble();
            var gateway = new BankIntegration(provider, clock);
            var payments = new Payments(clock, guarded ? PaymentsDefect.None : PaymentsDefect.NoReview);
            foreach (var id in new[] { "pay-11a", "pay-11b" })
            {
                payments.OnBookingCreated(Guid.NewGuid(), id);
                Pump(payments, gateway);
            }
            provider.DeclinedOperations.Add("capture");
            payments.OnTripCompleted(Guid.NewGuid(), "pay-11a");
            Pump(payments, gateway);                   // провайдер отклонил списание
            provider.DeclinedOperations.Clear();
            provider.Network = Network.LoseResponse;
            provider.StatusAvailable = false;
            payments.OnTripCompleted(Guid.NewGuid(), "pay-11b");
            Pump(payments, gateway);                   // исход списания неизвестен, status не отвечает
            payments.OnBookingCreated(Guid.NewGuid(), "pay-11c");
            Pump(payments, gateway);                   // исход заморозки неизвестен: деньги пассажира могут быть заморожены
            clock.Advance(TimeSpan.FromHours(2));
            PumpRetries(payments, gateway);
            payments.ReviewOverdueUnknowns();
            var holdFirst = payments.ReviewCases.Contains(("pay-11c", "unknown_timeout"))
                            && !payments.ReviewCases.Contains(("pay-11b", "unknown_timeout"));
            clock.Advance(TimeSpan.FromHours(23));
            PumpRetries(payments, gateway);
            payments.ReviewOverdueUnknowns();
            return holdFirst
                   && payments.ReviewCases.Contains(("pay-11a", "capture_declined"))
                   && payments.ReviewCases.Contains(("pay-11b", "unknown_timeout"));
        }),

        new(Saga, "not-executed-limit", "capture трижды не исполнен до срока: разбор вместо бесконечного повтора", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble();
            var gateway = new BankIntegration(provider, clock);
            var payments = new Payments(clock, guarded ? PaymentsDefect.None : PaymentsDefect.NoRetryLimit);
            payments.OnBookingCreated(Guid.NewGuid(), "pay-12");
            Pump(payments, gateway);                   // PaymentHeld
            payments.OnTripCompleted(Guid.NewGuid(), "pay-12");
            for (var round = 0; round < 10 && payments.Outbox.TryDequeue(out var capture); round++)
            {
                clock.Advance(TimeSpan.FromSeconds(61));   // шлюз отстаёт: команда доходит после своего executeBefore
                if (gateway.Handle(capture) is { } result) payments.OnResult(result);
            }
            // Тот же предел у возврата: три NotExecuted подряд закрывают возврат как неудачный.
            var refundRun = CapturedTrip(start, "pay-12r", guarded ? PaymentsDefect.None : PaymentsDefect.NoRetryLimit);
            refundRun.Payments.OnRefundRequested(new RefundCommand(Guid.NewGuid(), "auto-12r", "pay-12r", 5_000, "refund_rules", "double_charge"));
            for (var round = 0; round < 10 && refundRun.Payments.Outbox.TryDequeue(out var refund); round++)
            {
                refundRun.Clock.Advance(TimeSpan.FromSeconds(61));
                if (refundRun.Gateway.Handle(refund) is { } result) refundRun.Payments.OnResult(result);
            }
            return payments.ReviewCases.Contains(("pay-12", "not_executed_limit"))
                   && payments.Outbox.Count == 0
                   && provider.CallsFor("pay-12:capture") == 0    // после срока шлюз не вызывает провайдера
                   && refundRun.Payments.RefundStateOf("pay-12r", "auto-12r") == RefundState.Failed
                   && refundRun.Payments.Outbox.Count == 0;
        }),

        new(Saga, "hold-expired", "заморозка истекла у провайдера раньше отмены: отказ no_active_hold закрывает release", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble();
            var gateway = new BankIntegration(provider, clock);
            var payments = new Payments(clock, guarded ? PaymentsDefect.None : PaymentsDefect.IgnoreNoActiveHold);
            payments.OnBookingCreated(Guid.NewGuid(), "pay-13");
            Pump(payments, gateway);                   // PaymentHeld
            provider.ExpireHold("pay-13");             // провайдер сам снял заморозку по сроку авторизации
            payments.OnBookingCancelled(Guid.NewGuid(), "pay-13");
            Pump(payments, gateway);                   // release получает отказ no_active_hold
            return payments.StateOf("pay-13") == PaymentState.Released
                   && payments.Published.Contains(("PaymentReleased", "pay-13"));
        }),

        new(Saga, "result-duplicate", "результат шлюза доставлен повторно: NotExecuted учтён один раз, повтор команды один", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble();
            var gateway = new BankIntegration(provider, clock);
            var payments = new Payments(clock, guarded ? PaymentsDefect.None : PaymentsDefect.NoResultFencing);
            payments.OnBookingCreated(Guid.NewGuid(), "pay-21");
            Pump(payments, gateway);                   // PaymentHeld
            payments.OnTripCompleted(Guid.NewGuid(), "pay-21");
            var capture = payments.Outbox.Dequeue();
            clock.Advance(TimeSpan.FromSeconds(61));   // шлюз отстал: команда пришла после executeBefore
            var notExecuted = gateway.Handle(capture)!;
            payments.OnResult(notExecuted);
            payments.OnResult(notExecuted);            // обработчик упал до commit offset, Kafka доставила результат снова
            return payments.NotExecutedInRowOf("pay-21") == 1 && payments.Outbox.Count == 1;
        }),

        new(Saga, "cancel-free-window", "отмена в бесплатном окне после назначения водителя: платы нет, заморозка снята целиком", guarded =>
        {
            var policy = new CancellationPolicy(TimeSpan.FromMinutes(3), 15_000, checkWindow: guarded);
            var (clock, provider, gateway, payments, booking) = ConfirmedTrip(start, "pay-22", policy);
            clock.Advance(TimeSpan.FromMinutes(2));
            booking.CancelByPassenger();
            payments.OnBookingCancelled(Guid.NewGuid(), "pay-22", feeMinor: booking.CancellationFeeMinor);
            Pump(payments, gateway);
            return provider.CapturedMinor("pay-22") == 0 && !provider.HasActiveHold("pay-22")
                   && payments.StateOf("pay-22") == PaymentState.Released;
        }),

        new(Saga, "late-cancel-fee", "поздняя отмена: списана только плата за отмену, остаток заморозки освобождён", guarded =>
        {
            var policy = new CancellationPolicy(TimeSpan.FromMinutes(3), 15_000);
            var defect = guarded ? PaymentsDefect.None : PaymentsDefect.CaptureWholeHoldOnCancel;
            var (clock, provider, gateway, payments, booking) = ConfirmedTrip(start, "pay-23", policy, defect, eta: TimeSpan.FromMinutes(6));
            clock.Advance(TimeSpan.FromMinutes(4));    // водитель едет и не опаздывает
            booking.CancelByPassenger();
            payments.OnBookingCancelled(Guid.NewGuid(), "pay-23", feeMinor: booking.CancellationFeeMinor);
            Pump(payments, gateway);
            // Отмена с платой пришла, когда исход заморозки ещё не известен: плата запоминается и списывается после hold.
            var lagClock = new ManualClock(start);
            var lagProvider = new ProviderDouble { Network = Network.LoseResponse };
            var lagGateway = new BankIntegration(lagProvider, lagClock);
            var lagPayments = new Payments(lagClock, defect);
            lagPayments.OnBookingCreated(Guid.NewGuid(), "pay-23b");
            Pump(lagPayments, lagGateway);             // заморозка исполнена, ответ потерян: UNKNOWN
            lagPayments.OnBookingCancelled(Guid.NewGuid(), "pay-23b", feeMinor: 15_000);
            lagProvider.Network = Network.Ok;
            PumpRetries(lagPayments, lagGateway);      // status: заморозка есть → capture платы
            return booking.CancellationFeeMinor == 15_000 && provider.CapturedMinor("pay-23") == 15_000
                   && !provider.HasActiveHold("pay-23") && payments.StateOf("pay-23") == PaymentState.Captured
                   && lagProvider.CapturedMinor("pay-23b") == 15_000 && !lagProvider.HasActiveHold("pay-23b");
        }),

        new(Saga, "driver-late-no-fee", "водитель опоздал на 5 минут и больше (едет или приехал поздно, ровно 5 минут — тоже) или стоит в пути: платы нет; приехавшему вовремя плата идёт, хотя отмена позже и он ждёт на месте", guarded =>
        {
            var policy = new CancellationPolicy(TimeSpan.FromMinutes(3), 15_000, checkDriverLate: guarded);
            var late = ConfirmedTrip(start, "pay-24", policy, eta: TimeSpan.FromMinutes(3));
            late.Clock.Advance(TimeSpan.FromMinutes(9));               // обещана подача через 3 минуты, прошло 9
            late.Booking.CancelByPassenger();
            late.Payments.OnBookingCancelled(Guid.NewGuid(), "pay-24", feeMinor: late.Booking.CancellationFeeMinor);
            Pump(late.Payments, late.Gateway);
            var standing = ConfirmedTrip(start, "pay-25", policy, eta: TimeSpan.FromMinutes(6));
            standing.Clock.Advance(TimeSpan.FromMinutes(4));
            standing.Booking.CancelByPassenger(driverMovingToPickup: false);   // водитель стоит на месте
            standing.Payments.OnBookingCancelled(Guid.NewGuid(), "pay-25", feeMinor: standing.Booking.CancellationFeeMinor);
            Pump(standing.Payments, standing.Gateway);
            var arrivedLate = ConfirmedTrip(start, "pay-25b", policy, eta: TimeSpan.FromMinutes(3));
            arrivedLate.Clock.Advance(TimeSpan.FromMinutes(10));        // приехал на 9-й минуте при обещанной 3-й, отмена на 10-й
            arrivedLate.Booking.CancelByPassenger(driverArrivedAt: start + TimeSpan.FromMinutes(9));
            arrivedLate.Payments.OnBookingCancelled(Guid.NewGuid(), "pay-25b", feeMinor: arrivedLate.Booking.CancellationFeeMinor);
            Pump(arrivedLate.Payments, arrivedLate.Gateway);
            var onTime = ConfirmedTrip(start, "pay-25c", policy, eta: TimeSpan.FromMinutes(3));
            onTime.Clock.Advance(TimeSpan.FromMinutes(10));             // приехал вовремя, пассажир отменил через 7 минут ожидания
            onTime.Booking.CancelByPassenger(driverArrivedAt: start + TimeSpan.FromMinutes(3));
            onTime.Payments.OnBookingCancelled(Guid.NewGuid(), "pay-25c", feeMinor: onTime.Booking.CancellationFeeMinor);
            Pump(onTime.Payments, onTime.Gateway);
            var waiting = ConfirmedTrip(start, "pay-25d", policy, eta: TimeSpan.FromMinutes(3));
            waiting.Clock.Advance(TimeSpan.FromMinutes(10));            // приехал вовремя и стоит у подъезда: это не «не движется»
            waiting.Booking.CancelByPassenger(driverMovingToPickup: false, driverArrivedAt: start + TimeSpan.FromMinutes(3));
            var edge = ConfirmedTrip(start, "pay-25e", policy, eta: TimeSpan.FromMinutes(3));
            edge.Clock.Advance(TimeSpan.FromMinutes(10));               // приехал ровно через 5 минут после обещанного
            edge.Booking.CancelByPassenger(driverArrivedAt: start + TimeSpan.FromMinutes(8));
            return late.Provider.CapturedMinor("pay-24") == 0 && standing.Provider.CapturedMinor("pay-25") == 0
                   && late.Payments.StateOf("pay-24") == PaymentState.Released
                   && standing.Payments.StateOf("pay-25") == PaymentState.Released
                   && arrivedLate.Provider.CapturedMinor("pay-25b") == 0
                   && onTime.Provider.CapturedMinor("pay-25c") == 15_000
                   && waiting.Booking.CancellationFeeMinor == 15_000
                   && edge.Booking.CancellationFeeMinor == 0;
        }),

        new(Saga, "refund-repeat", "поддержка повторила решение по заявке, ответ на refund потерян: возврат один по ключу заявки", guarded =>
        {
            var (clock, provider, gateway, payments) = CapturedTrip(start, "pay-26",
                guarded ? PaymentsDefect.None : PaymentsDefect.RefundKeyFromEvent);
            provider.Network = Network.LoseResponse;
            var claim = new RefundCommand(Guid.NewGuid(), "claim-26", "pay-26", 10_000, "support", "partial");
            payments.OnRefundRequested(claim);
            Pump(payments, gateway);                   // возврат исполнен, ответ потерян: исход неизвестен
            provider.Network = Network.Ok;
            payments.OnRefundRequested(claim with { EventId = Guid.NewGuid() });   // повторная отправка той же заявки
            Pump(payments, gateway);
            PumpRetries(payments, gateway);            // status по ключу <paymentId>:refund:<claimId>
            return provider.RefundedMinor("pay-26") == 10_000
                   && payments.RefundStateOf("pay-26", "claim-26") == RefundState.Refunded
                   && payments.Published.Count(published => published.Event == "PaymentRefunded") == 1;
        }),

        new(Saga, "refund-late", "исход возврата неизвестен дольше часа: разбор; новый UNKNOWN его не меняет, поздний ответ закрывает — исполнен, отклонён или не исполнен", guarded =>
        {
            var (clock, provider, gateway, payments) = CapturedTrip(start, "pay-27",
                guarded ? PaymentsDefect.None : PaymentsDefect.ForgetRefundLateResult);
            provider.Network = Network.LoseResponse;
            provider.StatusAvailable = false;
            payments.OnRefundRequested(new RefundCommand(Guid.NewGuid(), "claim-27a", "pay-27", 5_000, "support", "partial"));
            Pump(payments, gateway);                   // возврат исполнен, ответа нет
            provider.DeclinedOperations.Add("refund");
            payments.OnRefundRequested(new RefundCommand(Guid.NewGuid(), "claim-27b", "pay-27", 5_000, "support", "partial"));
            Pump(payments, gateway);                   // провайдер отказал, ответ потерян
            provider.DeclinedOperations.Clear();
            provider.Network = Network.DropRequest;
            payments.OnRefundRequested(new RefundCommand(Guid.NewGuid(), "claim-27c", "pay-27", 5_000, "support", "partial"));
            Pump(payments, gateway);                   // запрос до провайдера не дошёл
            clock.Advance(TimeSpan.FromMinutes(61));
            PumpRetries(payments, gateway);
            payments.ReviewOverdueUnknowns();          // техническая сверка с шлюзом, а не решение о возврате
            PumpRetries(payments, gateway);            // status всё ещё не отвечает: разбор открыт, нового нет
            var reviews = payments.ReviewCases.Count(c => c == ("pay-27", "unknown_timeout"));
            provider.Network = Network.Ok;
            provider.StatusAvailable = true;
            PumpRetries(payments, gateway);            // поздний status по каждому ключу возврата
            return reviews == 3
                   && payments.RefundStateOf("pay-27", "claim-27a") == RefundState.Refunded
                   && payments.RefundStateOf("pay-27", "claim-27b") == RefundState.Failed
                   && payments.RefundStateOf("pay-27", "claim-27c") == RefundState.Failed
                   && payments.Published.Count(p => p == ("PaymentReviewResolved(refunded)", "pay-27")) == 1
                   && payments.Published.Count(p => p == ("PaymentReviewResolved(refund_failed)", "pay-27")) == 2
                   && provider.RefundedMinor("pay-27") == 5_000;
        }),

        new(Saga, "refund-initiator", "команду возврата принимают только от поддержки и правил автоматического возврата", guarded =>
        {
            var (_, provider, gateway, payments) = CapturedTrip(start, "pay-28",
                guarded ? PaymentsDefect.None : PaymentsDefect.TrustAnyRefundSender);
            payments.OnRefundRequested(new RefundCommand(Guid.NewGuid(), "manual-28", "pay-28", 45_000, "payments-oncall", "manual"));
            Pump(payments, gateway);
            return provider.RefundedMinor("pay-28") == 0
                   && payments.DeadLetters.Contains(("manual-28", "refund_sender_not_allowed"));
        }),

        new(Saga, "debt-blocks-order", "долг пассажира после неудачного списания: новый заказ только после взыскания этого долга, другое списание запрет не снимает", guarded =>
        {
            var debts = new PassengerDebts(enforce: guarded);
            debts.OnReviewResolved(Guid.NewGuid(), "rider-29", "pay-29", "debt");   // разбор capture_declined закрыт как долг
            var whileInDebt = debts.Create("rider-29");
            var neighbour = debts.Create("rider-30");                              // у другого пассажира долга нет
            debts.OnPaymentCaptured(Guid.NewGuid(), "rider-29", "pay-29b", "cancellation_fee");   // плата по другому заказу
            var afterFee = debts.Create("rider-29");
            debts.OnPaymentCaptured(Guid.NewGuid(), "rider-29", "pay-29", "debt_collected");
            var afterPayment = debts.Create("rider-29");
            return whileInDebt == "402 debt_unpaid" && afterFee == "402 debt_unpaid" && neighbour == "201" && afterPayment == "201";
        }),

        new(Saga, "debt-collect", "долг: прежняя карта снова отклонена, пассажир платит другой картой — одно списание новым ключом попытки, запрет снят", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble();
            var gateway = new BankIntegration(provider, clock);
            var payments = new Payments(clock, guarded ? PaymentsDefect.None : PaymentsDefect.DebtReusesKey);
            var debts = new PassengerDebts(enforce: true);
            DebtAfterDeclinedCapture(payments, gateway, provider, debts, "pay-35", "rider-35");
            var blocked = debts.Create("rider-35");
            provider.DeclinedCards.Add("card-old");
            payments.OnDebtPaymentRequested(debts.PayDebt("rider-35", "pay-35", "req-1", "card-old").Command!);
            Pump(payments, gateway);                   // прежняя карта снова отклонена, долг остаётся
            debts.Consume(payments.DebtOutcomes, "rider-35");
            var second = debts.PayDebt("rider-35", "pay-35", "req-2", "card-new");
            var busy = debts.PayDebt("rider-35", "pay-35", "req-3", "card-new");    // второе нажатие, пока попытка открыта
            var again = debts.PayDebt("rider-35", "pay-35", "req-2", "card-new");   // приложение повторило тот же запрос
            payments.OnDebtPaymentRequested(second.Command!);
            payments.OnDebtPaymentRequested(again.Command! with { EventId = Guid.NewGuid() });   // повтор доставки
            Pump(payments, gateway);
            debts.Consume(payments.DebtOutcomes, "rider-35");
            return blocked == "402 debt_unpaid"
                   && payments.Published.Contains(("PaymentCaptureFailed(debt_collection)", "pay-35"))
                   && busy.Status == "409 debt_payment_in_progress" && again == second
                   && payments.StateOf("pay-35") == PaymentState.Captured
                   && provider.CapturedMinor("pay-35") == Payments.DefaultFareMinor
                   && debts.Create("rider-35") == "201";
        }),

        new(Saga, "debt-two-debts", "у пассажира два долга: погашение одного запрет не снимает, второй гасится своей попыткой", guarded =>
        {
            var debts = new PassengerDebts(enforce: true, perPayment: guarded);
            debts.OnReviewResolved(Guid.NewGuid(), "rider-41", "pay-41a", "debt");
            debts.OnReviewResolved(Guid.NewGuid(), "rider-41", "pay-41b", "debt");   // второй разбор закрыт, пока первый не взыскан
            var secondDebt = debts.PayDebt("rider-41", "pay-41b", "req-41b", "card-1").Status;
            debts.OnPaymentCaptured(Guid.NewGuid(), "rider-41", "pay-41a", "debt_collected");
            var afterFirst = debts.Create("rider-41");
            debts.OnPaymentCaptured(Guid.NewGuid(), "rider-41", "pay-41b", "debt_collected");
            return secondDebt == "202" && afterFirst == "402 debt_unpaid" && debts.Create("rider-41") == "201";
        }),

        new(Saga, "debt-attempt-guards", "оплата долга: устаревший номер после переключения региона (и тот же номер с другой картой), повтор доставки и новая попытка при открытой не дают второго списания, Booking получает ответ", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble();
            var gateway = new BankIntegration(provider, clock);
            var payments = new Payments(clock, guarded ? PaymentsDefect.None : PaymentsDefect.DebtAttemptGuardsOff);
            var debts = new PassengerDebts(enforce: true);
            DebtAfterDeclinedCapture(payments, gateway, provider, debts, "pay-42", "rider-42");
            provider.DeclinedCards.Add("card-a");
            foreach (var request in new[] { "req-1", "req-2" })
            {
                payments.OnDebtPaymentRequested(debts.PayDebt("rider-42", "pay-42", request, "card-a").Command!);
                Pump(payments, gateway);               // попытки 1 и 2 отклонены
                debts.Consume(payments.DebtOutcomes, "rider-42");
            }
            payments.OnDebtPaymentRequested(new DebtPaymentCommand(Guid.NewGuid(), "pay-42", 2, "card-a"));   // повтор доставки закрытой
            payments.OnDebtPaymentRequested(new DebtPaymentCommand(Guid.NewGuid(), "pay-42", 2, "card-b"));   // тот же номер, другая карта
            Pump(payments, gateway);
            debts.Consume(payments.DebtOutcomes, "rider-42");
            var repeatAnswered = payments.DebtOutcomes.Count(o => o.Reason == "debt_collection" && o.Attempt == 2) == 2;
            var sameNumberStale = payments.DebtOutcomes.Count(o => o.Reason == "debt_attempt_stale" && o.Attempt == 2) == 1
                                  && provider.CallsFor("pay-42:debt:2") == 1;
            debts.LoseAttempts("rider-42", "pay-42", 0);   // переключение региона: реплика Booking отстала на две попытки
            payments.OnDebtPaymentRequested(debts.PayDebt("rider-42", "pay-42", "req-3", "card-b").Command!);   // снова номер 1
            Pump(payments, gateway);
            debts.Consume(payments.DebtOutcomes, "rider-42");
            var staleAnswered = payments.DebtOutcomes.Any(o => o.Reason == "debt_attempt_stale" && o.Attempt == 2);
            provider.Network = Network.LoseResponse;
            // Booking продолжает с номера 3. Без ответа на устаревший номер его попытка висит открытой: 409 навсегда.
            if (debts.PayDebt("rider-42", "pay-42", "req-4", "card-b").Command is not { } third) return false;
            payments.OnDebtPaymentRequested(third);
            Pump(payments, gateway);                   // списание с card-b прошло, ответ потерян
            provider.Network = Network.Ok;
            payments.OnDebtPaymentRequested(third with { EventId = Guid.NewGuid() });                    // повтор доставки
            payments.OnDebtPaymentRequested(new DebtPaymentCommand(Guid.NewGuid(), "pay-42", 4, "card-c"));   // новая при открытой
            Pump(payments, gateway);
            PumpRetries(payments, gateway);            // status по ключу третьей попытки: списано
            debts.Consume(payments.DebtOutcomes, "rider-42");
            return staleAnswered && repeatAnswered && sameNumberStale && third.Attempt == 3
                   && payments.DebtOutcomes.Any(o => o.Reason == "debt_attempt_in_progress" && o.Attempt == 4)
                   && provider.CapturedMinor("pay-42") == Payments.DefaultFareMinor
                   && payments.StateOf("pay-42") == PaymentState.Captured
                   && debts.Create("rider-42") == "201";
        }),

        new(Saga, "debt-unknown-review", "исход оплаты долга неизвестен дольше часа: разбор у дежурного; ответ провайдера, внесённый в журнал шлюза, снимает долг; ошибочный ввод находит сверка: «не исполнено» при списании закрывается captured без второй строки учёта, а после ошибочного «списано» долг возвращается, и прежний номер попытки его уже не снимает", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble();
            var gateway = new BankIntegration(provider, clock);
            var payments = new Payments(clock, guarded ? PaymentsDefect.None : PaymentsDefect.DebtUnknownForever);
            var debts = new PassengerDebts(enforce: true);
            DebtAfterDeclinedCapture(payments, gateway, provider, debts, "pay-43", "rider-43");
            provider.Network = Network.LoseResponse;
            provider.StatusAvailable = false;
            payments.OnDebtPaymentRequested(debts.PayDebt("rider-43", "pay-43", "req-1", "card-a").Command!);
            Pump(payments, gateway);                   // списание прошло, ответа нет, status тоже не отвечает
            clock.Advance(TimeSpan.FromMinutes(61));
            PumpRetries(payments, gateway);
            payments.ReviewOverdueUnknowns();
            var inReview = payments.StateOf("pay-43") == PaymentState.Review
                           && payments.ReviewCases.Contains(("pay-43", "unknown_timeout"));
            payments.ResolveReview("pay-43", "debt");  // решение без ответа провайдера разбор не закрывает
            var stillOpen = payments.StateOf("pay-43") == PaymentState.Review;
            var answer = gateway.RecordOperatorOutcome("pay-43:debt:1", Outcome.Completed, "prov-43");   // провайдер: списано
            if (answer is not null) payments.OnResult(answer);
            debts.Consume(payments.DebtOutcomes, "rider-43");
            // В третьей поездке списание по попытке прошло, а дежурные ошибочно внесли «не исполнено». Сверка находит
            // списание: разбор закрыт captured, долг снят, строка учёта одна.
            provider.Network = Network.Ok;
            provider.StatusAvailable = true;
            DebtAfterDeclinedCapture(payments, gateway, provider, debts, "pay-43c", "rider-43c");
            provider.Network = Network.LoseResponse;
            provider.StatusAvailable = false;
            payments.OnDebtPaymentRequested(debts.PayDebt("rider-43c", "pay-43c", "req-43c-1", "card-a").Command!);
            Pump(payments, gateway);                   // списание прошло, ответа нет
            clock.Advance(TimeSpan.FromMinutes(61));
            PumpRetries(payments, gateway);
            payments.ReviewOverdueUnknowns();
            var missed = gateway.RecordOperatorOutcome("pay-43c:debt:1", Outcome.NotExecuted);
            if (missed is not null) payments.OnResult(missed);
            debts.Consume(payments.DebtOutcomes, "rider-43c");
            payments.OnReconciliationMismatch("pay-43c", provider.CapturedMinor("pay-43c"));
            payments.ResolveReview("pay-43c", "captured");
            debts.OnReviewResolved(Guid.NewGuid(), "rider-43c", "pay-43c", "captured");
            var found = missed is { ResolvedBy: "operator" }
                        && payments.CapturedMinorOf("pay-43c") == Payments.DefaultFareMinor
                        && provider.CallsFor("pay-43c:debt:1") == 1
                        && debts.Create("rider-43c") == "201";
            // Во второй поездке попытка до провайдера не дошла, а дежурные ошибочно внесли «списано». Сверка возвращает
            // долг; оплата тем же номером 1 и той же картой — debt_attempt_stale, Booking нумерует дальше, долг гасит попытка 2.
            var wrongClock = new ManualClock(start);
            var wrongProvider = new ProviderDouble();
            var wrongGateway = new BankIntegration(wrongProvider, wrongClock);
            var wrong = new Payments(wrongClock, guarded ? PaymentsDefect.None : PaymentsDefect.DebtUnknownForever);
            var wrongDebts = new PassengerDebts(enforce: true);
            DebtAfterDeclinedCapture(wrong, wrongGateway, wrongProvider, wrongDebts, "pay-43b", "rider-43b");
            wrongProvider.Network = Network.DropRequest;
            wrongProvider.StatusAvailable = false;
            wrong.OnDebtPaymentRequested(wrongDebts.PayDebt("rider-43b", "pay-43b", "req-43b-1", "card-a").Command!);
            Pump(wrong, wrongGateway);                 // запрос не дошёл, исход неизвестен
            wrongClock.Advance(TimeSpan.FromMinutes(61));
            PumpRetries(wrong, wrongGateway);
            wrong.ReviewOverdueUnknowns();
            var mistake = wrongGateway.RecordOperatorOutcome("pay-43b:debt:1", Outcome.Completed, "prov-43b");
            if (mistake is not null) wrong.OnResult(mistake);
            wrongDebts.Consume(wrong.DebtOutcomes, "rider-43b");   // Booking снял долг по ошибочному «списано»
            wrong.OnReconciliationMismatch("pay-43b", wrongProvider.CapturedMinor("pay-43b"));
            wrong.ResolveReview("pay-43b", "debt");    // списания нет: долг возвращается
            wrongDebts.OnReviewResolved(Guid.NewGuid(), "rider-43b", "pay-43b", "debt");
            wrongProvider.Network = Network.Ok;
            wrongProvider.StatusAvailable = true;
            if (wrongDebts.PayDebt("rider-43b", "pay-43b", "req-43b-2", "card-a").Command is { } again)
                wrong.OnDebtPaymentRequested(again);   // Booking выдал номер 1 заново, карта та же
            wrongDebts.Consume(wrong.DebtOutcomes, "rider-43b");
            var debtKept = wrongDebts.Create("rider-43b") == "402 debt_unpaid";
            if (wrongDebts.PayDebt("rider-43b", "pay-43b", "req-43b-3", "card-a").Command is { } next)
            {
                wrong.OnDebtPaymentRequested(next);
                Pump(wrong, wrongGateway);
            }
            wrongDebts.Consume(wrong.DebtOutcomes, "rider-43b");
            return inReview && stillOpen && answer is { ResolvedBy: "operator" }
                   && payments.Published.Contains(("PaymentReviewResolved(captured)", "pay-43"))
                   && payments.CapturedMinorOf("pay-43") == Payments.DefaultFareMinor
                   && debts.Create("rider-43") == "201" && found
                   && debtKept && wrong.Published.Contains(("PaymentCaptureFailed(debt_attempt_stale)", "pay-43b"))
                   && wrongProvider.CallsFor("pay-43b:debt:2") == 1
                   && wrongProvider.CapturedMinor("pay-43b") == Payments.DefaultFareMinor
                   && wrong.CapturedMinorOf("pay-43b") == Payments.DefaultFareMinor
                   && wrongDebts.Create("rider-43b") == "201";
        }),

        new(Saga, "double-charge-refund", "сверка нашла двойное списание: один разбор на случай, автовозврат по строке лишнего списания закрывает его, полный возврат по заявке потом проходит; неизвестный исход автовозврата — свой разбор, поздний ответ, исполнено или отказ, закрывает оба", guarded =>
        {
            var defect = guarded ? PaymentsDefect.None : PaymentsDefect.DuplicateRefundFromFare;
            var (clock, provider, gateway, payments) = CapturedTrip(start, "pay-44", defect);
            provider.ChargeAgain("pay-44", Payments.DefaultFareMinor);   // провайдер списал второй раз
            payments.OnDuplicateCaptureFound("pay-44", "case-44", Payments.DefaultFareMinor);
            payments.OnDuplicateCaptureFound("pay-44", "case-44", Payments.DefaultFareMinor);   // следующая сверка нашла то же
            payments.OnRefundRequested(new RefundCommand(Guid.NewGuid(), "case-44", "pay-44", Payments.DefaultFareMinor,
                "refund_rules", "double_charge"));
            Pump(payments, gateway);
            payments.OnRefundRequested(new RefundCommand(Guid.NewGuid(), "claim-44", "pay-44", Payments.DefaultFareMinor,
                "support", "full"));                   // позже: оператор вернул всю поездку по заявке
            Pump(payments, gateway);
            // Исход автовозврата неизвестен дольше часа: свой разбор unknown_timeout; поздний ответ закрывает оба разбора.
            var silent = CapturedTrip(start, "pay-44b", defect);
            silent.Provider.ChargeAgain("pay-44b", Payments.DefaultFareMinor);
            silent.Payments.OnDuplicateCaptureFound("pay-44b", "case-44b", Payments.DefaultFareMinor);
            silent.Provider.Network = Network.LoseResponse;
            silent.Provider.StatusAvailable = false;
            silent.Payments.OnRefundRequested(new RefundCommand(Guid.NewGuid(), "case-44b", "pay-44b", Payments.DefaultFareMinor,
                "refund_rules", "double_charge"));
            Pump(silent.Payments, silent.Gateway);     // возврат исполнен, ответа нет
            Overdue(silent, TimeSpan.FromMinutes(61));
            Reconnect(silent);
            // Тот же автовозврат провайдер отклонил, ответа нет: поздний отказ тоже закрывает оба разбора.
            var refused = CapturedTrip(start, "pay-44c", defect);
            refused.Provider.ChargeAgain("pay-44c", Payments.DefaultFareMinor);
            refused.Payments.OnDuplicateCaptureFound("pay-44c", "case-44c", Payments.DefaultFareMinor);
            refused.Provider.Network = Network.LoseResponse;
            refused.Provider.StatusAvailable = false;
            refused.Provider.DeclinedOperations.Add("refund");
            refused.Payments.OnRefundRequested(new RefundCommand(Guid.NewGuid(), "case-44c", "pay-44c", Payments.DefaultFareMinor,
                "refund_rules", "double_charge"));
            Pump(refused.Payments, refused.Gateway);   // возврат отклонён, ответа нет
            Overdue(refused, TimeSpan.FromMinutes(61));
            Reconnect(refused);
            return payments.ReviewCases.Count(c => c == ("pay-44", "double_charge")) == 1
                   && refused.Payments.RefundStateOf("pay-44c", "case-44c") == RefundState.Failed
                   && refused.Payments.Published.Count(p => p == ("PaymentReviewResolved(refund_failed)", "pay-44c")) == 2
                   && payments.Published.Contains(("PaymentReviewResolved(refunded)", "pay-44"))
                   && payments.RefundStateOf("pay-44", "case-44") == RefundState.Refunded
                   && payments.RefundStateOf("pay-44", "claim-44") == RefundState.Refunded
                   && provider.CapturedMinor("pay-44") - provider.RefundedMinor("pay-44") == 0
                   && silent.Payments.ReviewCases.Contains(("pay-44b", "unknown_timeout"))
                   && silent.Payments.RefundStateOf("pay-44b", "case-44b") == RefundState.Refunded
                   && silent.Payments.Published.Count(p => p == ("PaymentReviewResolved(refunded)", "pay-44b")) == 2;
        }),

        new(Saga, "review-late-hold", "ответ по hold пришёл после разбора unknown_timeout: заморозка есть — разбор закрыт и заморозка отменённого заказа снята, а завершённая за это время поездка списана; отказ — PaymentHoldFailed и закрытый разбор, а после завершённой поездки — разбор trip_without_hold", guarded =>
        {
            var defect = guarded ? PaymentsDefect.None : PaymentsDefect.DropReviewResults;
            var held = Silent(start, defect);
            held.Payments.OnBookingCreated(Guid.NewGuid(), "pay-51");
            Pump(held.Payments, held.Gateway);         // заморозка исполнена, ответ потерян, status не отвечает
            held.Payments.OnBookingCancelled(Guid.NewGuid(), "pay-51");   // Booking отменил заказ, пока исход неизвестен
            Overdue(held, TimeSpan.FromMinutes(61));
            Reconnect(held);                           // поздний status: заморозка есть
            var declined = Silent(start, defect);
            declined.Provider.DeclinedOperations.Add("hold");
            declined.Payments.OnBookingCreated(Guid.NewGuid(), "pay-52");
            Pump(declined.Payments, declined.Gateway); // банк отказал, ответ потерян
            Overdue(declined, TimeSpan.FromMinutes(61));
            Reconnect(declined);                       // поздний status: отказ
            // Поездка завершилась, пока hold в разборе (после переключения региона Booking впереди Payments):
            // завершение запоминается, поздний ответ «заморожено» доводит до capture, отказ — разбор trip_without_hold.
            var completed = Silent(start, defect);
            completed.Payments.OnBookingCreated(Guid.NewGuid(), "pay-51b");
            Pump(completed.Payments, completed.Gateway);
            Overdue(completed, TimeSpan.FromMinutes(61));
            completed.Payments.OnTripCompleted(Guid.NewGuid(), "pay-51b");
            Reconnect(completed);                      // поздний status: заморозка есть → capture
            var noHold = Silent(start, defect);
            noHold.Provider.DeclinedOperations.Add("hold");
            noHold.Payments.OnBookingCreated(Guid.NewGuid(), "pay-52b");
            Pump(noHold.Payments, noHold.Gateway);
            Overdue(noHold, TimeSpan.FromMinutes(61));
            noHold.Payments.OnTripCompleted(Guid.NewGuid(), "pay-52b");
            Reconnect(noHold);                         // поздний status: отказ, а поездка уже была
            return completed.Payments.StateOf("pay-51b") == PaymentState.Captured
                   && completed.Provider.CapturedMinor("pay-51b") == Payments.DefaultFareMinor
                   && completed.Payments.Published.Contains(("PaymentReviewResolved(held)", "pay-51b"))
                   && noHold.Payments.ReviewCases.Contains(("pay-52b", "trip_without_hold"))
                   && held.Payments.ReviewCases.Contains(("pay-51", "unknown_timeout"))
                   && held.Payments.Published.Contains(("PaymentReviewResolved(held)", "pay-51"))
                   && held.Payments.StateOf("pay-51") == PaymentState.Released && !held.Provider.HasActiveHold("pay-51")
                   && declined.Payments.ReviewCases.Contains(("pay-52", "unknown_timeout"))
                   && declined.Payments.StateOf("pay-52") == PaymentState.Failed
                   && declined.Payments.Published.Contains(("PaymentHoldFailed", "pay-52"))
                   && declined.Payments.Published.Contains(("PaymentReviewResolved(hold_failed)", "pay-52"));
        }),

        new(Saga, "review-late-capture", "ответ по capture пришёл после суток в разборе: списано — CAPTURED и закрытый разбор; отказ — новый разбор capture_declined, его дежурный закрывает долгом; не исполнено — новый разбор capture_not_executed", guarded =>
        {
            var defect = guarded ? PaymentsDefect.None : PaymentsDefect.DropReviewResults;
            var captured = HeldThenSilent(start, "pay-53", defect);
            captured.Payments.OnTripCompleted(Guid.NewGuid(), "pay-53");
            Pump(captured.Payments, captured.Gateway); // списание прошло, ответ потерян
            Overdue(captured, TimeSpan.FromHours(25));
            Reconnect(captured);
            var declined = HeldThenSilent(start, "pay-54", defect);
            declined.Provider.DeclinedOperations.Add("capture");
            declined.Payments.OnTripCompleted(Guid.NewGuid(), "pay-54");
            Pump(declined.Payments, declined.Gateway);
            Overdue(declined, TimeSpan.FromHours(25));
            Reconnect(declined);                       // поздний status: отказ списания
            declined.Payments.ResolveReview("pay-54", "debt");   // исход известен: решение дежурного по порогу города
            var lost = HeldThenSilent(start, "pay-54b", defect);
            lost.Provider.Network = Network.DropRequest;
            lost.Payments.OnTripCompleted(Guid.NewGuid(), "pay-54b");
            Pump(lost.Payments, lost.Gateway);         // команда до провайдера не дошла
            Overdue(lost, TimeSpan.FromHours(25));
            Reconnect(lost);                           // поздний status: NOT_FOUND после срока — не исполнено
            return lost.Payments.ReviewCases.Contains(("pay-54b", "capture_not_executed"))
                   && lost.Payments.StateOf("pay-54b") == PaymentState.Review
                   && lost.Provider.CapturedMinor("pay-54b") == 0
                   && captured.Payments.StateOf("pay-53") == PaymentState.Captured
                   && captured.Payments.CapturedMinorOf("pay-53") == Payments.DefaultFareMinor
                   && captured.Payments.Published.Contains(("PaymentReviewResolved(captured)", "pay-53"))
                   && declined.Payments.ReviewCases.Contains(("pay-54", "capture_declined"))
                   && declined.Payments.Published.Contains(("PaymentCaptureFailed", "pay-54"))
                   && declined.Payments.StateOf("pay-54") == PaymentState.Debt
                   && declined.Payments.Published.Contains(("PaymentReviewResolved(debt)", "pay-54"));
        }),

        new(Saga, "review-late-release", "ответ по release пришёл после разбора: снято или снимать нечего (no_active_hold) — RELEASED и закрытый разбор; не исполнено — новый разбор release_not_executed; обычный отказ release тоже уходит в разбор", guarded =>
        {
            var defect = guarded ? PaymentsDefect.None : PaymentsDefect.DropReviewResults;
            var released = HeldThenSilent(start, "pay-55", defect);
            released.Payments.OnBookingCancelled(Guid.NewGuid(), "pay-55");
            Pump(released.Payments, released.Gateway); // заморозка снята, ответ потерян
            Overdue(released, TimeSpan.FromMinutes(61));
            Reconnect(released);
            var lost = HeldThenSilent(start, "pay-56", defect);
            lost.Provider.Network = Network.DropRequest;
            lost.Payments.OnBookingCancelled(Guid.NewGuid(), "pay-56");
            Pump(lost.Payments, lost.Gateway);         // команда до провайдера не дошла
            Overdue(lost, TimeSpan.FromMinutes(61));
            Reconnect(lost);                           // поздний status: NOT_FOUND после срока — не исполнено
            var refused = HeldThenSilent(start, "pay-57", defect);
            refused.Provider.Network = Network.Ok;
            refused.Provider.DeclinedOperations.Add("release");
            refused.Payments.OnBookingCancelled(Guid.NewGuid(), "pay-57");
            Pump(refused.Payments, refused.Gateway);
            var expired = HeldThenSilent(start, "pay-57b", defect);
            expired.Provider.ExpireHold("pay-57b");    // заморозка истекла у провайдера раньше отмены
            expired.Payments.OnBookingCancelled(Guid.NewGuid(), "pay-57b");
            Pump(expired.Payments, expired.Gateway);   // отказ no_active_hold, ответ потерян
            Overdue(expired, TimeSpan.FromMinutes(61));
            Reconnect(expired);                        // поздний status: снимать нечего
            return expired.Payments.StateOf("pay-57b") == PaymentState.Released
                   && expired.Payments.Published.Contains(("PaymentReviewResolved(released)", "pay-57b"))
                   && released.Payments.StateOf("pay-55") == PaymentState.Released && !released.Provider.HasActiveHold("pay-55")
                   && released.Payments.Published.Contains(("PaymentReviewResolved(released)", "pay-55"))
                   && lost.Payments.ReviewCases.Contains(("pay-56", "release_not_executed"))
                   && lost.Payments.StateOf("pay-56") == PaymentState.Review
                   && refused.Payments.ReviewCases.Contains(("pay-57", "release_declined"));
        }),

        new(Saga, "review-late-debt", "ответ по оплате долга пришёл после разбора: списано — долг снят и разбор закрыт, возврат потом проходит; отказ — долг остаётся, разбор закрыт, новая попытка доступна", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble();
            var gateway = new BankIntegration(provider, clock);
            var payments = new Payments(clock, guarded ? PaymentsDefect.None : PaymentsDefect.DropReviewResults);
            var run = (clock, provider, gateway, payments);
            var debts = new PassengerDebts(enforce: true);   // у пассажира два долга: один взыскан, второй остаётся
            DebtAfterDeclinedCapture(payments, gateway, provider, debts, "pay-58", "rider-58");
            DebtAfterDeclinedCapture(payments, gateway, provider, debts, "pay-59", "rider-58");
            provider.Network = Network.LoseResponse;
            provider.StatusAvailable = false;
            provider.DeclinedCards.Add("card-empty");
            payments.OnDebtPaymentRequested(debts.PayDebt("rider-58", "pay-58", "req-58", "card-a").Command!);
            payments.OnDebtPaymentRequested(debts.PayDebt("rider-58", "pay-59", "req-59", "card-empty").Command!);
            Pump(payments, gateway);                   // одно списание прошло, другое отклонено; ответов нет
            Overdue(run, TimeSpan.FromMinutes(61));
            var inReview = payments.StateOf("pay-58") == PaymentState.Review && payments.StateOf("pay-59") == PaymentState.Review;
            payments.OnDebtPaymentRequested(new DebtPaymentCommand(Guid.NewGuid(), "pay-58", 2, "card-z"));   // новая, пока прошлая в разборе
            var busy = payments.DebtOutcomes.Any(o => o is { PaymentId: "pay-58", Reason: "debt_attempt_in_progress", Attempt: 2 })
                       && provider.CallsFor("pay-58:debt:2") == 0;
            Reconnect(run);                            // поздний status по ключам попыток
            debts.Consume(payments.DebtOutcomes, "rider-58");
            payments.OnRefundRequested(new RefundCommand(Guid.NewGuid(), "claim-58", "pay-58", 10_000, "support", "partial"));
            Pump(payments, gateway);                   // возврат после взыскания долга видит списание у провайдера
            var next = debts.PayDebt("rider-58", "pay-59", "req-59b", "card-b");
            var started = next.Command is { } again && payments.OnDebtPaymentRequested(again);
            return inReview && busy
                   && payments.StateOf("pay-58") == PaymentState.Captured
                   && payments.Published.Contains(("PaymentReviewResolved(captured)", "pay-58"))
                   && payments.RefundStateOf("pay-58", "claim-58") == RefundState.Refunded
                   && provider.RefundedMinor("pay-58") == 10_000
                   // первый итог debt закрыл разбор отказа списания, второй — разбор попытки оплаты долга
                   && payments.Published.Count(p => p == ("PaymentReviewResolved(debt)", "pay-59")) == 2
                   && payments.Published.Contains(("PaymentCaptureFailed(debt_collection)", "pay-59"))
                   && debts.Create("rider-58") == "402 debt_unpaid" && next.Status == "202" && started;
        }),

        new(Saga, "review-operator-outcome", "status недоступен дольше срока разбора: решение без ответа провайдера разбор неизвестного исхода не закрывает, ответ, внесённый в журнал шлюза, закрывает; «не исполнено» вносится только после срока команды и окна урегулирования", guarded =>
        {
            var run = HeldThenSilent(start, "pay-60", guarded ? PaymentsDefect.None : PaymentsDefect.OperatorClosesUnknown);
            run.Payments.OnTripCompleted(Guid.NewGuid(), "pay-60");
            Pump(run.Payments, run.Gateway);           // списание прошло, ответ потерян
            Overdue(run, TimeSpan.FromHours(25));
            run.Payments.ResolveReview("pay-60", "debt");                  // догадка дежурного без ответа провайдера
            var answer = run.Gateway.RecordOperatorOutcome("pay-60:capture", Outcome.Completed, "prov-60");
            if (answer is not null) run.Payments.OnResult(answer);
            var overwrite = run.Gateway.RecordOperatorOutcome("pay-60:capture", Outcome.Declined);   // журнал не переписывается
            var early = HeldThenSilent(start, "pay-60b", PaymentsDefect.None);
            early.Provider.Network = Network.DropRequest;
            early.Payments.OnTripCompleted(Guid.NewGuid(), "pay-60b");
            Pump(early.Payments, early.Gateway);       // команда не дошла, исход неизвестен
            var tooEarly = early.Gateway.RecordOperatorOutcome("pay-60b:capture", Outcome.NotExecuted);   // до срока и окна
            early.Clock.Advance(Payments.CommandTimeout + TimeSpan.FromSeconds(10));
            var inWindow = early.Gateway.RecordOperatorOutcome("pay-60b:capture", Outcome.NotExecuted);   // срок прошёл, окно — нет
            early.Clock.Advance(BankIntegration.SettleWindow - TimeSpan.FromSeconds(10));
            var afterWindow = early.Gateway.RecordOperatorOutcome("pay-60b:capture", Outcome.NotExecuted);
            return answer is { ResolvedBy: "operator" } && overwrite is null
                   && tooEarly is null && inWindow is null
                   && afterWindow is { Outcome: Outcome.NotExecuted, ResolvedBy: "operator" }
                   && run.Payments.StateOf("pay-60") == PaymentState.Captured
                   && run.Payments.Published.Contains(("PaymentReviewResolved(captured)", "pay-60"))
                   && !run.Payments.Published.Contains(("PaymentReviewResolved(debt)", "pay-60"));
        }),

        new(Saga, "debt-attempt-key", "ответ по долгу с чужим номером попытки или пока платёж ждёт обычный capture уходит в DLQ, ledger не меняется", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble();
            var gateway = new BankIntegration(provider, clock);
            var payments = new Payments(clock, guarded ? PaymentsDefect.None : PaymentsDefect.DebtLooseKey);
            var run = (clock, provider, gateway, payments);
            var debts = new PassengerDebts(enforce: true);
            DebtAfterDeclinedCapture(payments, gateway, provider, debts, "pay-61", "rider-61");
            payments.OnBookingCreated(Guid.NewGuid(), "pay-62");
            Pump(payments, gateway);                   // PaymentHeld
            provider.Network = Network.LoseResponse;
            provider.StatusAvailable = false;
            payments.OnTripCompleted(Guid.NewGuid(), "pay-62");
            payments.OnDebtPaymentRequested(debts.PayDebt("rider-61", "pay-61", "req-61", "card-a").Command!);
            Pump(payments, gateway);                   // capture по pay-62 и попытка 1 по pay-61 без ответа
            var foreign = new ProviderResult("pay-61", "debt_capture", "pay-61:debt:7", Outcome.Completed, "status", "ref-x")
            {
                PaymentEpoch = 1, ExecuteBefore = clock.Now + Payments.CommandTimeout,
            };
            var misplaced = new ProviderResult("pay-62", "debt_capture", "pay-62:debt:1", Outcome.Completed, "status", "ref-y")
            {
                PaymentEpoch = 1, ExecuteBefore = clock.Now + Payments.CommandTimeout,
            };
            payments.OnResult(foreign);
            payments.OnResult(misplaced);
            var untouched = payments.StateOf("pay-61") == PaymentState.Debt && payments.CapturedMinorOf("pay-62") == 0;
            Reconnect(run);                            // настоящие ответы по точным ключам
            return untouched
                   && payments.DeadLetters.Contains(("pay-61:debt:7", "result_envelope_mismatch"))
                   && payments.DeadLetters.Contains(("pay-62:debt:1", "result_envelope_mismatch"))
                   && payments.StateOf("pay-61") == PaymentState.Captured
                   && payments.CapturedMinorOf("pay-61") == Payments.DefaultFareMinor
                   && payments.StateOf("pay-62") == PaymentState.Captured
                   && payments.CapturedMinorOf("pay-62") == Payments.DefaultFareMinor;
        }),

        new(Saga, "debt-retry-key", "попытка оплаты долга не исполнена до срока: повтор той же попытки с тем же ключом и картой, одно списание, затем возврат; после третьего «не исполнено» подряд — отказ, повторов больше нет", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble();
            var gateway = new BankIntegration(provider, clock);
            var payments = new Payments(clock, guarded ? PaymentsDefect.None : PaymentsDefect.DebtRetryGenericKey);
            var debts = new PassengerDebts(enforce: true);
            DebtAfterDeclinedCapture(payments, gateway, provider, debts, "pay-63", "rider-63");
            payments.OnDebtPaymentRequested(debts.PayDebt("rider-63", "pay-63", "req-63", "card-a").Command!);
            var first = payments.Outbox.Dequeue();
            clock.Advance(TimeSpan.FromSeconds(61));   // шлюз отстал: команда дошла после executeBefore
            if (gateway.Handle(first) is { } notExecuted) payments.OnResult(notExecuted);
            var retry = payments.Outbox.TryPeek(out var command) ? command : null;
            Pump(payments, gateway);
            debts.Consume(payments.DebtOutcomes, "rider-63");
            payments.OnRefundRequested(new RefundCommand(Guid.NewGuid(), "claim-63", "pay-63", 10_000, "support", "partial"));
            Pump(payments, gateway);
            // Шлюз отстаёт трижды подряд: тот же предел, что у остальных операций, — попытка закрывается отказом.
            DebtAfterDeclinedCapture(payments, gateway, provider, debts, "pay-63b", "rider-63b");
            payments.OnDebtPaymentRequested(debts.PayDebt("rider-63b", "pay-63b", "req-63b", "card-a").Command!);
            var sent = 0;
            for (; sent < 10 && payments.Outbox.TryDequeue(out var late); sent++)
            {
                clock.Advance(TimeSpan.FromSeconds(61));
                if (gateway.Handle(late) is { } result) payments.OnResult(result);
            }
            var limitClosed = sent == Payments.NotExecutedLimit && provider.CallsFor("pay-63b:debt:1") == 0
                              && payments.StateOf("pay-63b") == PaymentState.Debt
                              && payments.DebtOutcomes.Any(o => o is { PaymentId: "pay-63b", Reason: "debt_collection", Attempt: 1 });
            return limitClosed && retry is { IdempotencyKey: "pay-63:debt:1", PaymentMethod: "card-a" }
                   && provider.CallsFor("pay-63:debt:1") == 1
                   && payments.StateOf("pay-63") == PaymentState.Captured
                   && provider.CapturedMinor("pay-63") == Payments.DefaultFareMinor
                   && debts.Create("rider-63") == "201"
                   && payments.RefundStateOf("pay-63", "claim-63") == RefundState.Refunded
                   && provider.RefundedMinor("pay-63") == 10_000;
        }),

        new(Saga, "refund-id-colon", "refundId с двоеточием сломал бы разбор ключа <paymentId>:refund:<refundId>: команда уходит в DLQ, провайдер не вызывается", guarded =>
        {
            var (_, provider, gateway, payments) = CapturedTrip(start, "pay-64",
                guarded ? PaymentsDefect.None : PaymentsDefect.AllowRefundIdColon);
            payments.OnRefundRequested(new RefundCommand(Guid.NewGuid(), "claim:64", "pay-64", 10_000, "support", "partial"));
            Pump(payments, gateway);
            return payments.DeadLetters.Contains(("claim:64", "refund_id_invalid"))
                   && payments.RefundStateOf("pay-64", "claim:64") is null
                   && provider.RefundedMinor("pay-64") == 0;
        }),

        new(Saga, "cancel-fee-debt", "списание платы за позднюю отмену отклонено, разбор закрыт долгом: долг равен плате, а не цене поездки, и пассажир гасит ровно её; ручное «списано» по плате учитывает тоже её", guarded =>
        {
            var policy = new CancellationPolicy(TimeSpan.FromMinutes(3), 15_000);
            var trip = ConfirmedTrip(start, "pay-65", policy, guarded ? PaymentsDefect.None : PaymentsDefect.DebtFromFare,
                eta: TimeSpan.FromMinutes(6));
            var debts = new PassengerDebts(enforce: true);
            trip.Clock.Advance(TimeSpan.FromMinutes(4));   // водитель едет и не опаздывает
            trip.Booking.CancelByPassenger();
            trip.Provider.ExpireHold("pay-65");            // авторизация истекла, списание платы провайдер отклонит
            trip.Provider.DeclinedOperations.Add("capture");
            trip.Payments.OnBookingCancelled(Guid.NewGuid(), "pay-65", feeMinor: trip.Booking.CancellationFeeMinor);
            Pump(trip.Payments, trip.Gateway);             // разбор capture_declined
            trip.Provider.DeclinedOperations.Clear();
            trip.Payments.ResolveReview("pay-65", "debt"); // сумма не ниже порога города: долг
            debts.OnReviewResolved(Guid.NewGuid(), "rider-65", "pay-65", "debt");
            trip.Payments.OnDebtPaymentRequested(debts.PayDebt("rider-65", "pay-65", "req-65", "card-a").Command!);
            Pump(trip.Payments, trip.Gateway);
            debts.Consume(trip.Payments.DebtOutcomes, "rider-65");
            // Во второй поездке шлюз трижды получил команду платы после срока; дежурный списал плату вручную.
            var lagging = ConfirmedTrip(start, "pay-65b", policy, guarded ? PaymentsDefect.None : PaymentsDefect.DebtFromFare,
                eta: TimeSpan.FromMinutes(6));
            lagging.Clock.Advance(TimeSpan.FromMinutes(4));
            lagging.Booking.CancelByPassenger();
            lagging.Payments.OnBookingCancelled(Guid.NewGuid(), "pay-65b", feeMinor: lagging.Booking.CancellationFeeMinor);
            for (var round = 0; round < 10 && lagging.Payments.Outbox.TryDequeue(out var capture); round++)
            {
                lagging.Clock.Advance(TimeSpan.FromSeconds(61));   // команда доходит до шлюза после своего executeBefore
                if (lagging.Gateway.Handle(capture) is { } result) lagging.Payments.OnResult(result);
            }
            lagging.Payments.ResolveReview("pay-65b", "captured");
            return trip.Booking.CancellationFeeMinor == 15_000
                   && lagging.Payments.ReviewCases.Contains(("pay-65b", "not_executed_limit"))
                   && lagging.Payments.CapturedMinorOf("pay-65b") == 15_000
                   && trip.Payments.ReviewCases.Contains(("pay-65", "capture_declined"))
                   && trip.Provider.CapturedMinor("pay-65") == 15_000
                   && trip.Payments.CapturedMinorOf("pay-65") == 15_000
                   && trip.Payments.StateOf("pay-65") == PaymentState.Captured
                   && debts.Create("rider-65") == "201";
        }),

        new(Saga, "confirm-needs-all", "заказ подтверждается только при трёх результатах: одной заморозки без проверки риска или без водителя мало", guarded =>
        {
            var clock = new ManualClock(start);
            var noRisk = new BookingSaga(clock, confirmNeedsRiskAndDriver: guarded);
            noRisk.OnPaymentHeld();
            noRisk.OnDriverAssigned();                 // проверка риска ещё идёт
            var noDriver = new BookingSaga(clock, confirmNeedsRiskAndDriver: guarded);
            noDriver.OnPaymentHeld();
            noDriver.OnFraudPassed();                  // водитель ещё не найден
            var early = (noRisk.Status, noDriver.Status, noRisk.StartTrip());
            noRisk.OnFraudPassed();
            noDriver.OnDriverAssigned();
            return early == ("PENDING", "PENDING", "409 not_confirmed")
                   && noRisk.Status == "CONFIRMED" && noDriver.Status == "CONFIRMED";
        }),

        new(Saga, "refund-amount-limit", "возврат только после списания и вместе с прошлыми не больше списанного: лишняя команда не доходит до провайдера", guarded =>
        {
            var (_, provider, gateway, payments) = CapturedTrip(start, "pay-37",
                guarded ? PaymentsDefect.None : PaymentsDefect.NoRefundAmountCheck);     // списано 45 000
            payments.OnRefundRequested(new RefundCommand(Guid.NewGuid(), "claim-37a", "pay-37", 30_000, "support", "partial"));
            Pump(payments, gateway);
            payments.OnRefundRequested(new RefundCommand(Guid.NewGuid(), "claim-37b", "pay-37", 20_000, "support", "partial"));
            Pump(payments, gateway);                   // вместе 50 000 — больше списанного
            payments.OnBookingCreated(Guid.NewGuid(), "pay-38");
            Pump(payments, gateway);                   // только заморозка, списания ещё нет
            payments.OnRefundRequested(new RefundCommand(Guid.NewGuid(), "claim-38", "pay-38", 10_000, "support", "full"));
            Pump(payments, gateway);
            return provider.RefundedMinor("pay-37") == 30_000
                   && provider.CallsFor("pay-37:refund:claim-37b") == 0
                   && provider.CallsFor("pay-38:refund:claim-38") == 0
                   && payments.Published.Count(published => published.Event == "PaymentRefundFailed") == 2;
        }),

        new(Payouts, "accrual-on-trip", "списание после поездки отклонено: водителю начислено по завершённой поездке один раз, плата за отмену — по отмене", guarded =>
        {
            var clock = new ManualClock(start);
            var payouts = new PayoutLedger(clock, waitForReconciliation: true) { AccrueOnTrip = guarded };
            var completed = Guid.NewGuid();
            payouts.OnTripCompleted(completed, "trip-31", "drv-31", 36_000);
            payouts.OnTripCompleted(completed, "trip-31", "drv-31", 36_000);          // повтор того же события
            payouts.OnTripCompleted(Guid.NewGuid(), "trip-31", "drv-31", 36_000);     // переигранная копия с новым eventId
            // capture_declined: PaymentCaptured по trip-31 не придёт, разбор закроется долгом пассажира
            payouts.OnBookingCancelled(Guid.NewGuid(), "trip-32", "drv-31", 15_000);  // поздняя отмена с платой
            payouts.OnBookingCancelled(Guid.NewGuid(), "trip-33", "drv-31", 0);       // отмена в бесплатном окне
            return payouts.Balance("drv-31") == 51_000;
        }),

        new(Payouts, "payout-after-failover", "бывшая площадка провела выплату, ledger Payouts резерва отстал: до сверки с выпиской банка выплата не повторяется", guarded =>
        {
            var clock = new ManualClock(start);
            var bank = new ProviderDouble();
            var payoutId = PayoutLedger.PayoutId("drv-16", "2026-12-19");
            var oldSite = new BankIntegration(bank, clock);
            oldSite.Handle(new ProviderCommand(payoutId, "payout", $"{payoutId}:payout", clock.Now.AddSeconds(60), 1, null, 150_000));
            clock.Advance(TimeSpan.FromMinutes(5));   // банк перевёл деньги; ни ledger Payouts, ни журнал шлюза не доехали до резерва
            var payouts = new PayoutLedger(clock, waitForReconciliation: guarded) { CellEpoch = 2 };
            payouts.Accrue("drv-16", 150_000);
            payouts.Pay("drv-16", "2026-12-19");      // в реплике выплата ещё не отправлена
            var backup = new BankIntegration(bank, clock) { CellEpoch = 2 };
            payouts.Promote();
            foreach (var command in payouts.Due())
                if (backup.Handle(command) is { } result) payouts.OnResult(result);
            payouts.Reconcile(bank.Statement());      // сверка ledger Payouts с выпиской банка за окно RPO
            foreach (var command in payouts.Due())
                if (backup.Handle(command) is { } result) payouts.OnResult(result);
            return bank.Effects == 1 && payouts.IsPaid(payoutId);
        }),

        new(Payouts, "payout-request-after-failover", "выплата по запросу водителя проведена бывшей площадкой, строки в реплике нет: сверка создаёт её проведённой, отклонённая строка выписки остаток не меняет", guarded =>
        {
            var clock = new ManualClock(start);
            var bank = new ProviderDouble();
            var requestId = PayoutLedger.PayoutId("drv-17", "req-42");
            var rejectedId = PayoutLedger.PayoutId("drv-17", "req-41");
            var oldSite = new BankIntegration(bank, clock);
            oldSite.Handle(new ProviderCommand(rejectedId, "payout", $"{rejectedId}:payout", clock.Now.AddSeconds(60), 1, null, 20_000));
            bank.Reject($"{rejectedId}:payout");      // банк отклонил прошлый запрос: счёт был закрыт
            oldSite.Handle(new ProviderCommand(requestId, "payout", $"{requestId}:payout", clock.Now.AddSeconds(60), 1, null, 80_000));
            clock.Advance(TimeSpan.FromMinutes(5));   // ни строки выплат, ни журнал шлюза не доехали до резерва
            var payouts = new PayoutLedger(clock, waitForReconciliation: true, applyUnknownEntries: guarded) { CellEpoch = 2 };
            payouts.Accrue("drv-17", 50_000);         // в реплике остаток не выплачен, начисление последней поездки (30 000) не доехало
            var backup = new BankIntegration(bank, clock) { CellEpoch = 2 };
            payouts.Promote();
            payouts.Reconcile(bank.Statement());      // в выписке проведённая выплата и отклонённая, которых нет в ledger резерва
            var negative = payouts.Balance("drv-17") < 0;
            payouts.Pay("drv-17", "2026-12-19");      // суточный пакет после сверки: остаток отрицательный, выплаты нет
            payouts.Accrue("drv-17", 30_000);         // начисление восстановлено из зеркала событий
            payouts.Pay("drv-17", "2026-12-20");
            foreach (var command in payouts.Due())
                if (backup.Handle(command) is { } result) payouts.OnResult(result);
            return negative && bank.CallsFor($"{requestId}:payout") == 1 && bank.Effects == 2
                   && payouts.Balance("drv-17") == 0;
        }),

        new(Payouts, "payout-accepted-after-failover", "банк принял выплату бывшей площадки, но не провёл: резерв её не повторяет, а отказ из следующей выписки возвращает остаток", guarded =>
        {
            var clock = new ManualClock(start);
            var bank = new ProviderDouble { PayoutsPending = true };   // банк проводит выплаты позже, чем принимает
            var payoutId = PayoutLedger.PayoutId("drv-18", "2026-12-19");
            var oldSite = new BankIntegration(bank, clock);
            oldSite.Handle(new ProviderCommand(payoutId, "payout", $"{payoutId}:payout", clock.Now.AddSeconds(60), 1, null, 120_000));
            clock.Advance(TimeSpan.FromMinutes(5));   // результат шлюза бывшей площадки не доехал до резерва
            var payouts = new PayoutLedger(clock, waitForReconciliation: true, trackAccepted: guarded) { CellEpoch = 2 };
            payouts.Accrue("drv-18", 120_000);
            payouts.Pay("drv-18", "2026-12-19");      // в реплике выплата отправляется, исхода нет
            var backup = new BankIntegration(bank, clock) { CellEpoch = 2 };
            payouts.Promote();
            payouts.Reconcile(bank.Statement());      // в выписке выплата принята, но не проведена
            foreach (var command in payouts.Due())
                if (backup.Handle(command) is { } result) payouts.OnResult(result);
            bank.Reject($"{payoutId}:payout");        // банк отклонил выплату: счёт водителя закрыт
            payouts.Reconcile(bank.Statement());      // следующая выписка
            return bank.Effects == 1 && payouts.State(payoutId) == PayoutState.Failed
                   && payouts.Balance("drv-18") == 120_000;
        }),

        new(Payouts, "payout-reject-after-accept", "обычный день: Completed шлюза по выплате — «принята банком», поздний отказ из выписки возвращает остаток", guarded =>
        {
            var clock = new ManualClock(start);
            var bank = new ProviderDouble { PayoutsPending = true };
            var gateway = new BankIntegration(bank, clock);
            var payouts = new PayoutLedger(clock, waitForReconciliation: true, trackAccepted: guarded);
            payouts.Accrue("drv-19", 90_000);
            payouts.Pay("drv-19", "2026-12-19");
            foreach (var command in payouts.Due())
                if (gateway.Handle(command) is { } result) payouts.OnResult(result);   // банк принял выплату
            var payoutId = PayoutLedger.PayoutId("drv-19", "2026-12-19");
            bank.Reject($"{payoutId}:payout");        // банк отклонил её после приёма
            payouts.Reconcile(bank.Statement());      // суточная сверка пакета
            return payouts.State(payoutId) == PayoutState.Failed && payouts.Balance("drv-19") == 90_000
                   && payouts.Published.Contains(("PayoutFailed", payoutId));
        }),

        new(Payouts, "payout-result-duplicate", "отказ банка пришёл повтором результата и выпиской: остаток возвращается водителю один раз", guarded =>
        {
            var clock = new ManualClock(start);
            var bank = new ProviderDouble { PayoutsPending = true };
            var gateway = new BankIntegration(bank, clock);
            var payouts = new PayoutLedger(clock, waitForReconciliation: true, fenceResults: guarded);
            payouts.Accrue("drv-21", 70_000);
            payouts.Pay("drv-21", "2026-12-19");
            foreach (var command in payouts.Due())
                if (gateway.Handle(command) is { } result) payouts.OnResult(result);   // принята банком
            var payoutId = PayoutLedger.PayoutId("drv-21", "2026-12-19");
            bank.Reject($"{payoutId}:payout");
            var declined = gateway.Recheck($"{payoutId}:payout")!;   // плановый status: отказ после приёма
            payouts.OnResult(declined);
            payouts.OnResult(declined);               // Kafka доставила результат повторно
            payouts.Reconcile(bank.Statement());      // тот же отказ в выписке
            return payouts.Balance("drv-21") == 70_000
                   && payouts.Published.Count(published => published.Event == "PayoutFailed") == 1;
        }),

        new(Payouts, "driver-fault-withhold", "поддержка подтвердила вину водителя: PaymentRefunded с driverRef удерживает сумму возврата из начисления один раз по refundId; копия с новым eventId и возврат без вины водителя остаток не меняют", guarded =>
        {
            var (clock, provider, gateway, payments) = CapturedTrip(start, "pay-70", PaymentsDefect.None);   // списано 45 000
            var payouts = new PayoutLedger(clock, waitForReconciliation: true) { WithholdOncePerRefund = guarded };
            payouts.OnTripCompleted(Guid.NewGuid(), "trip-70", "drv-70", 36_000);
            payouts.Pay("drv-70", "2026-12-20");      // суточный пакет: начисленное выплачено
            payments.OnRefundRequested(new RefundCommand(Guid.NewGuid(), "claim-70", "pay-70", 10_000, "support", "driver_fault",
                DriverRef: "drv-70"));                // поддержка подтвердила вину водителя
            payments.OnRefundRequested(new RefundCommand(Guid.NewGuid(), "claim-70b", "pay-70", 5_000, "support", "partial"));
            Pump(payments, gateway);                  // вина не подтверждена: убыток на платформе
            foreach (var refunded in payments.Refunded) payouts.OnPaymentRefunded(refunded);
            // PaymentRefunded по заявке claim-70 несёт водителя из команды; без него удерживать не с кого.
            if (payments.Refunded.FirstOrDefault(refunded => refunded.RefundId == "claim-70") is not { DriverRef: "drv-70" } fault)
                return false;
            payouts.OnPaymentRefunded(fault);         // Kafka доставила то же событие повторно
            // Тот же итог возврата с новым eventId: после переключения региона Payments резерва повторил команду
            // по тому же ключу операции, журнал шлюза вернул прежний Completed.
            payouts.OnPaymentRefunded(fault with { EventId = Guid.NewGuid() });
            var withheld = payouts.Balance("drv-70");
            payouts.Pay("drv-70", "2026-12-21");      // остаток отрицательный: выплаты нет
            payouts.OnTripCompleted(Guid.NewGuid(), "trip-71", "drv-70", 36_000);   // удержание гасится следующим начислением
            return provider.RefundedMinor("pay-70") == 15_000 && payments.Refunded.Count == 2
                   && payments.Refunded.Any(refunded => refunded.RefundId == "claim-70b" && refunded.DriverRef is null)
                   && withheld == -10_000 && payouts.Due().Count == 1 && payouts.Balance("drv-70") == 26_000;
        }),

        new(Cells, "trip-before-hold", "после переключения TripCompleted пришёл раньше подтверждённого hold: списание после hold", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble();
            var payments = new Payments(clock, guarded ? PaymentsDefect.None : PaymentsDefect.ForgetEarlyCompletion);
            payments.OnBookingCreated(Guid.NewGuid(), "pay-14");
            var hold = payments.Outbox.Dequeue();
            new BankIntegration(provider, clock).Handle(hold);   // бывшая площадка заморозила деньги, результат потерян в окне RPO
            clock.Advance(TimeSpan.FromSeconds(20));
            payments.OnTripCompleted(Guid.NewGuid(), "pay-14");  // приложение водителя досылает завершение в резерв
            var backup = new BankIntegration(provider, clock) { CellEpoch = 2 };
            payments.OnResult(backup.Handle(hold)!);             // сверка: status по ключу pay-14:hold
            Pump(payments, backup);
            return payments.StateOf("pay-14") == PaymentState.Captured
                   && provider.Effects == 2                       // одна заморозка и одно списание
                   && !provider.HasActiveHold("pay-14");
        }),

        new(Cells, "no-repeat-after-failover", "бывшая площадка уже заморозила и списала, реплика Payments отстала: резерв не повторяет ни hold, ни capture", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble();
            var created = Guid.NewGuid();
            var oldPayments = new Payments(clock);
            var oldSite = new BankIntegration(provider, clock);
            oldPayments.OnBookingCreated(created, "pay-15");
            Pump(oldPayments, oldSite);                // эпоха 1: hold исполнен
            oldPayments.OnTripCompleted(Guid.NewGuid(), "pay-15");
            Pump(oldPayments, oldSite);                // эпоха 1: capture исполнен; ни ledger, ни журнал шлюза не доехали до резерва
            clock.Advance(TimeSpan.FromMinutes(5));
            var defect = guarded ? GatewayDefect.None : GatewayDefect.IgnorePaymentEpoch;
            var backupPayments = new Payments(clock) { CellEpoch = 2 };
            var backup = new BankIntegration(provider, clock, defect) { CellEpoch = 2 };
            backupPayments.OnBookingCreated(created, "pay-15", cellEpoch: 1);   // платёж из зеркала: заказ эпохи 1
            Pump(backupPayments, backup);
            backupPayments.OnTripCompleted(Guid.NewGuid(), "pay-15");          // приложение водителя досылает завершение
            Pump(backupPayments, backup);
            return backupPayments.StateOf("pay-15") == PaymentState.Captured
                   && provider.Effects == 2                    // одна заморозка и одно списание
                   && provider.CallsFor("pay-15:hold") == 1 && provider.CallsFor("pay-15:capture") == 1;
        }),

        new(Cells, "result-stale", "после переключения резерв заново разрешил прошлую попытку capture: её NotExecuted не считается новым", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble();
            var oldSite = new BankIntegration(provider, clock);
            var payments = new Payments(clock, guarded ? PaymentsDefect.None : PaymentsDefect.NoResultFencing);
            payments.OnBookingCreated(Guid.NewGuid(), "pay-31");
            Pump(payments, oldSite);                   // PaymentHeld
            payments.OnTripCompleted(Guid.NewGuid(), "pay-31");
            var first = payments.Outbox.Dequeue();     // capture, попытка 1
            clock.Advance(TimeSpan.FromSeconds(61));
            payments.OnResult(oldSite.Handle(first)!); // NotExecuted: Payments отправил попытку 2
            payments.CellEpoch = 2;                    // переключение региона
            var backup = new BankIntegration(provider, clock) { CellEpoch = 2 };
            payments.OnResult(backup.Handle(first)!);  // попытка 1 доставлена резерву повторно: NotExecuted с новым eventId
            var second = payments.Outbox.Dequeue();
            clock.Advance(TimeSpan.FromSeconds(61));
            payments.OnResult(backup.Handle(second)!); // попытка 2 тоже опоздала
            return payments.StateOf("pay-31") == PaymentState.CapturePending
                   && payments.NotExecutedInRowOf("pay-31") == 2 && payments.StaleResults == 1;
        }),

        new(Cells, "old-writer-no-effects", "бывший писатель без lease не вызывает банк, карты и push: внешних эффектов от него ноль", guarded =>
        {
            var clock = new ManualClock(start);
            var lease = new LeaseStore(clock);
            var oldSite = new CellSite("primary", lease, clock, selfFence: true);
            var newSite = new CellSite("backup", lease, clock, selfFence: true);
            oldSite.Heartbeat();
            lease.Isolate("primary");                  // разрыв сети: основная площадка не видит резерв и наблюдателя
            clock.Advance(TimeSpan.FromSeconds(31));   // TTL lease и запас истекли
            newSite.TakeOver();
            var bank = new ProviderDouble();
            var maps = new MapsProviderDouble();
            var push = new PushProviderDouble();
            Func<bool>? oldLease = guarded ? () => oldSite.AcceptsWrites : null;   // без защиты интеграции не смотрят на lease
            var hold = new ProviderCommand("pay-32", "hold", "pay-32:hold", clock.Now.AddSeconds(60), 1, 1);
            new BankIntegration(bank, clock) { Lease = oldLease }.Handle(hold);   // команды ещё лежат у бывшей площадки
            new MapsIntegration(clock, maps, checkBoundary: true) { Lease = oldLease }.Handle("req-32", clock.Now.AddSeconds(3));
            new NotificationIntegration(push) { Lease = oldLease }.Send("push-32");
            var fromOldWriter = bank.Effects + maps.Calls + push.Sent;
            var backup = new BankIntegration(bank, clock) { CellEpoch = lease.Epoch, Lease = () => newSite.AcceptsWrites };
            backup.Handle(hold);                       // новый писатель: заказ прошлой эпохи, сначала status, затем один hold
            return lease.Writer == "backup" && fromOldWriter == 0 && bank.Effects == 1;
        }),

        new(Cells, "cell-epoch", "запись бывшей площадки с прошлой эпохой писателя после переключения уходит в сверку", guarded =>
        {
            var cell = new CellStore(checkEpoch: guarded);
            cell.Promote(2);                           // резерв получил новую эпоху
            cell.Write("trip-12", "COMPLETED", epoch: 2);
            var accepted = cell.Write("trip-12", "CANCELLED", epoch: 1);  // бывшая площадка ещё пишет
            return !accepted && cell.Read("trip-12") == "COMPLETED" && cell.Reconciliation.Count == 1;
        }),

        new(Cells, "split-brain", "разрыв сети: бывший писатель ограничивает себя по lease, писатель всегда один", guarded =>
        {
            var clock = new ManualClock(start);
            var lease = new LeaseStore(clock);
            var primary = new CellSite("primary", lease, clock, selfFence: guarded);
            var backup = new CellSite("backup", lease, clock, selfFence: true);
            primary.Heartbeat();
            lease.Isolate("primary");                  // основная площадка не видит резерв и наблюдателя
            var maxWriters = 0;
            for (var step = 0; step < 12; step++)
            {
                clock.Advance(TimeSpan.FromSeconds(5));
                primary.Heartbeat();
                backup.Heartbeat();
                backup.TakeOver();
                maxWriters = Math.Max(maxWriters, new[] { primary, backup }.Count(site => site.AcceptsWrites));
            }
            return lease.Writer == "backup" && lease.Epoch == 2 && maxWriters == 1;
        }),

        new(Maps, "maps-version", "опоздавшая версия адреса не откатывает AddressSearchProjection", guarded =>
        {
            var projection = new AddressProjection(new ManualClock(start), checkVersion: guarded, reportLag: true);
            projection.Apply("place-1", "Москва, Россия", sourceVersion: 2);
            projection.Apply("place-1", "Москва (устаревшая запись)", sourceVersion: 1);
            return projection.Query("place-1") is { Name: "Москва, Россия", Version: 2 };
        }),

        new(Maps, "maps-stale-replay", "переигранная старая версия после окна свежести не обновляет asOf и не делает проекцию fresh", guarded =>
        {
            var clock = new ManualClock(start);
            var projection = new AddressProjection(clock, checkVersion: guarded, reportLag: true);
            projection.Apply("place-replay", "Москва, Россия", sourceVersion: 2);
            clock.Advance(TimeSpan.FromSeconds(31));   // новых версий нет дольше 30 секунд
            projection.Apply("place-replay", "Москва (старое событие)", sourceVersion: 1);
            return projection.Query("place-replay") is { Consistency: "stale", Version: 2 };
        }),

        new(Maps, "maps-stale", "отставание проекции видно клиенту: not_ready, fresh, stale", guarded =>
        {
            var clock = new ManualClock(start);
            var projection = new AddressProjection(clock, checkVersion: true, reportLag: guarded);
            var empty = projection.Query("place-1").Consistency;
            projection.Apply("place-1", "Москва, Россия", sourceVersion: 2);
            var fresh = projection.Query("place-1").Consistency;
            clock.Advance(TimeSpan.FromSeconds(31));   // обработчик Kafka остановился
            var lagging = projection.Query("place-1").Consistency;
            return (empty, fresh, lagging) == ("not_ready", "fresh", "stale");
        }),

        new(Maps, "maps-deadline", "результат маршрута после executeBefore не применяется", guarded =>
        {
            var clock = new ManualClock(start);
            var routes = new RouteRequests(clock, checkDeadline: guarded);
            routes.Request("route-1", TimeSpan.FromSeconds(3));
            clock.Advance(TimeSpan.FromSeconds(4));
            return !routes.Complete("route-1");
        }),

        new(Maps, "maps-quota", "всплеск подсказок не тратит резерв квоты котировок", guarded =>
        {
            var budget = new QuotaBudget(daily: 100, reserveByPurpose: guarded);
            var suggestions = Enumerable.Range(0, 100).Count(_ => budget.TryTake("suggestion_refresh"));
            return budget.TryTake("quote") && suggestions == 15;
        }),

        new(Maps, "maps-request-boundary", "повтор requestId, истёкший executeBefore и ошибка провайдера: один внешний вызов на requestId", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new MapsProviderDouble();
            var maps = new MapsIntegration(clock, provider, checkBoundary: guarded);
            var first = maps.Handle("req-1", clock.Now.AddSeconds(3));
            var repeat = maps.Handle("req-1", clock.Now.AddSeconds(3));
            clock.Advance(TimeSpan.FromSeconds(4));
            var expired = maps.Handle("req-expired", clock.Now.AddSeconds(-1));
            provider.Fails = true;
            var failed = maps.Handle("req-error", clock.Now.AddSeconds(10));
            var failedRepeat = maps.Handle("req-error", clock.Now.AddSeconds(10));
            return first?.State == MapsResultState.Completed
                   && repeat?.State == MapsResultState.Completed
                   && expired?.State == MapsResultState.Expired
                   && failed?.State == MapsResultState.Failed
                   && failedRepeat?.State == MapsResultState.Failed
                   && provider.Calls == 2;
        }),

        new(Tenants, "tenant-claim", "tenantId из заголовка не переопределяет claim", guarded =>
        {
            var databases = new Dictionary<string, List<string>> { ["tenant-a"] = ["trip-a"], ["tenant-b"] = ["trip-b"] };
            var access = new TenantAccess(databases, trustClaimOnly: guarded);
            var trips = access.ListTrips(claimTenantId: "tenant-a", headerTenantId: "tenant-b");
            return trips is null && access.Denied == 1;
        }),

        new(Tenants, "tenant-cache", "ключ кеша строится из tenant context: соседний партнёр получает промах", guarded =>
        {
            var cache = new TenantCache(scopeByTenant: guarded);
            cache.Put("tenant-a", "trips:today", "trip-a");
            return cache.Get("tenant-b", "trips:today") is null && cache.Get("tenant-a", "trips:today") == "trip-a";
        }),

        new(Tenants, "tenant-dlq", "replay из DLQ не пишет сообщение партнёра в базу другого партнёра", guarded =>
        {
            var databases = new Dictionary<string, List<string>> { ["tenant-a"] = [], ["tenant-b"] = [] };
            var replay = new DlqReplay(databases, checkTenant: guarded);
            replay.Replay(operatorTenantScope: "tenant-a", new DeadLetter("tenant-b", "trip-b"));
            return databases["tenant-a"].Count == 0 && replay.Rejected == 1;
        }),

        new(Data, "event-version", "порядок событий — пара (cellEpoch, aggregateVersion): старое событие пропускается, событие новой эпохи побеждает при любом номере версии", guarded =>
        {
            var view = new TripView(checkVersion: guarded);
            view.Apply(new TripEvent(Guid.NewGuid(), "trip-1", 2, "CONFIRMED"));
            var replayed = new TripEvent(Guid.NewGuid(), "trip-1", 1, "PENDING");   // переигрывание из __dlq
            view.Apply(replayed);
            view.Apply(replayed);                                                   // повтор того же сообщения
            view.Apply(new TripEvent(Guid.NewGuid(), "trip-2", 3, "CONFIRMED"));    // из зеркала; реплика БД резерва его не получила
            view.Apply(new TripEvent(Guid.NewGuid(), "trip-2", 3, "CANCELLED", CellEpoch: 2));   // резерв выпустил версию 3 заново
            view.Apply(new TripEvent(Guid.NewGuid(), "trip-3", 4, "CONFIRMED"));                 // (1, 4)
            view.Apply(new TripEvent(Guid.NewGuid(), "trip-3", 3, "CANCELLED", CellEpoch: 2));   // (2, 3) новее (1, 4)
            view.Apply(new TripEvent(Guid.NewGuid(), "trip-3", 5, "COMPLETED"));                 // (1, 5) старше (2, 3)
            return view.StatusOf("trip-1") == "CONFIRMED" && view.StatusOf("trip-2") == "CANCELLED"
                   && view.StatusOf("trip-3") == "CANCELLED" && view.SkippedStale == 2;
        }),

        new(Data, "payment-version", "копия BookingCreated с новым eventId, старой версией и старой эпохой не пересоздаёт платёж и не повторяет hold", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble();
            var gateway = new BankIntegration(provider, clock) { CellEpoch = 2 };
            var payments = new Payments(clock, guarded ? PaymentsDefect.None : PaymentsDefect.IgnoreEventVersion) { CellEpoch = 2 };
            payments.OnBookingCreated(Guid.NewGuid(), "pay-33", cellEpoch: 1);   // заказ создан до переключения
            Pump(payments, gateway);                                               // PaymentHeld
            payments.OnTripCompleted(Guid.NewGuid(), "pay-33", cellEpoch: 2, version: 4);
            Pump(payments, gateway);                                               // PaymentCaptured
            payments.OnBookingCreated(Guid.NewGuid(), "pay-33", cellEpoch: 1, version: 1);   // старая копия с новым eventId
            Pump(payments, gateway);
            return payments.StateOf("pay-33") == PaymentState.Captured
                   && payments.Published.Count(published => published.Event == "PaymentHeld") == 1
                   && provider.Effects == 2;
        }),

        new(Data, "legacy-via-gateway", "откат шага платежей к монолиту: монолит идёт к банку только через шлюз с тем же ключом, второй заморозки нет", guarded =>
        {
            var clock = new ManualClock(start);
            var provider = new ProviderDouble();
            var gateway = new BankIntegration(provider, clock);
            var payments = new Payments(clock);
            payments.OnBookingCreated(Guid.NewGuid(), "pay-34");
            Pump(payments, gateway);                   // Payments заморозил деньги через шлюз
            clock.Advance(TimeSpan.FromSeconds(5));
            // откат: монолит доводит заказ поимённо и повторяет шаг заморозки с тем же ключом
            var legacyHold = new ProviderCommand("pay-34", "hold", "pay-34:hold", clock.Now.AddSeconds(60), 1, 1, Payments.DefaultFareMinor);
            if (guarded) gateway.Handle(legacyHold);
            else provider.Execute(legacyHold);         // ошибка: модуль монолита вызывает банк сам
            return provider.CallsFor("pay-34:hold") == 1 && provider.Effects == 1;
        }),

        new(Data, "migration-rollback", "откат миграции Booking не теряет поездки после cutover", guarded =>
        {
            var legacy = new Dictionary<string, string> { ["trip-old"] = "COMPLETED" };
            var migration = new BookingMigration(legacy, replayOnRollback: guarded);
            migration.Cutover();
            migration.CreateTrip("trip-new");
            migration.Rollback();                      // shadow-read нашёл расхождение
            return legacy.ContainsKey("trip-new") && legacy["trip-old"] == "COMPLETED";
        }),

        new(Data, "cutover-interval", "откат шага саги не отнимает у нового сервиса заказы, начатые им до отката", guarded =>
        {
            var clock = new ManualClock(start);
            var routing = new StepRouting(clock, TimeSpan.FromMinutes(5), keepHistory: guarded);
            routing.SwitchTo("payments");             // шаг платежей переходит к Payments через 5 минут
            var beforeSwitch = routing.OwnerOf(clock.Now);
            clock.Advance(TimeSpan.FromMinutes(10));
            var inFlight = clock.Now;                  // заказ создан после отметки, его ведёт Payments
            clock.Advance(TimeSpan.FromMinutes(15));
            routing.SwitchTo("monolith");             // откат: новые заказы снова в монолит
            clock.Advance(TimeSpan.FromMinutes(10));
            return beforeSwitch == "monolith"
                   && routing.OwnerOf(inFlight) == "payments"
                   && routing.OwnerOf(clock.Now) == "monolith";
        }),

        new(Data, "routing-copy-age", "копия таблицы интервалов, не видевшая новый интервал, не берёт заказ из него: шаг ждёт подтверждения копии", guarded =>
        {
            var clock = new ManualClock(start);                                   // часы записи таблицы и API-фасада
            var monolithClock = new ManualClock(start + TimeSpan.FromSeconds(30)); // часы экземпляра монолита спешат на 30 с
            void Advance(TimeSpan delta) { clock.Advance(delta); monolithClock.Advance(delta); }
            var routing = new StepRouting(clock, TimeSpan.FromMinutes(5), keepHistory: true);
            var monolithCopy = new RoutingCopy(routing, monolithClock, checkConfirmation: guarded);
            var serviceCopy = new RoutingCopy(routing, clock, checkConfirmation: guarded);
            Advance(TimeSpan.FromSeconds(1));
            routing.SwitchTo("booking");               // интервал Booking через 5 минут; копия монолита его не получила
            var lateWrite = routing.Open(clock.Now + TimeSpan.FromMinutes(2), "monolith"); // задержанная запись отклонена
            Advance(TimeSpan.FromSeconds(309));
            serviceCopy.Refresh();                     // копия сервиса подтверждена только что
            var createdAt = clock.Now;                 // заказ из нового интервала: позже C + 4 минуты, но раньше C + 5 минут по часам монолита
            var takers = new List<string>();
            if (monolithCopy.OwnerOf(createdAt) == "monolith") takers.Add("monolith");
            if (serviceCopy.OwnerOf(createdAt) == "booking") takers.Add("booking");
            monolithCopy.Refresh();                    // копия монолита догнала etcd, событие обработано повторно
            if (monolithCopy.OwnerOf(createdAt) == "monolith") takers.Add("monolith");
            return !lateWrite && takers.SequenceEqual(["booking"]);
        }),

        new(Data, "cutover-share", "раскатка на 10 % заказов по хешу номера заказа: все шаги заказа у одного исполнителя, откат строкой 0 % начатые заказы не переносит", guarded =>
        {
            var clock = new ManualClock(start);
            var routing = new StepRouting(clock, TimeSpan.FromMinutes(5), keepHistory: true);
            routing.SwitchTo("payments", share: 10);   // пилот: 10 % новых заказов к Payments через 5 минут
            clock.Advance(TimeSpan.FromMinutes(10));
            var createdAt = clock.Now;
            var orders = Enumerable.Range(0, 400).Select(i => $"trip-{i}").ToList();
            // Корзина — по номеру заказа. Без защиты — по ключу события: заморозка и списание одного заказа
            // попадают в разные корзины и к разным исполнителям.
            string KeyOf(string tripId, string step) => guarded ? tripId : $"{tripId}:{step}";
            var holdAt = orders.ToDictionary(tripId => tripId, tripId => routing.OwnerOf(createdAt, KeyOf(tripId, "hold")));
            var atService = orders.Count(tripId => holdAt[tripId] == "payments");
            clock.Advance(TimeSpan.FromMinutes(15));
            routing.SwitchTo("payments", share: 0);    // SLO горит: откат строкой с долей 0 %
            clock.Advance(TimeSpan.FromMinutes(10));
            var captureAt = orders.ToDictionary(tripId => tripId, tripId => routing.OwnerOf(createdAt, KeyOf(tripId, "capture")));
            var afterRollback = orders.Select(tripId => routing.OwnerOf(clock.Now, tripId)).Distinct().ToList();
            return orders.All(tripId => holdAt[tripId] == captureAt[tripId])
                   && atService is > 20 and < 60
                   && afterRollback.SequenceEqual(["monolith"]);
        }),
    ];

    // Поездка подтверждена: hold исполнен, риск проверен, водитель назначен с обещанным временем подачи.
    private static (ManualClock Clock, ProviderDouble Provider, BankIntegration Gateway, Payments Payments, BookingSaga Booking)
        ConfirmedTrip(DateTimeOffset start, string paymentId, CancellationPolicy policy,
            PaymentsDefect defect = PaymentsDefect.None, TimeSpan? eta = null)
    {
        var clock = new ManualClock(start);
        var provider = new ProviderDouble();
        var gateway = new BankIntegration(provider, clock);
        var payments = new Payments(clock, defect);
        var booking = new BookingSaga(clock, policy: policy);
        payments.OnBookingCreated(Guid.NewGuid(), paymentId);
        Pump(payments, gateway);
        booking.OnFraudPassed();
        booking.OnDriverAssigned(eta);
        if (payments.Published.Contains(("PaymentHeld", paymentId))) booking.OnPaymentHeld();
        return (clock, provider, gateway, payments, booking);
    }

    // Поездка завершена и оплачена: hold и capture исполнены.
    private static (ManualClock Clock, ProviderDouble Provider, BankIntegration Gateway, Payments Payments)
        CapturedTrip(DateTimeOffset start, string paymentId, PaymentsDefect defect)
    {
        var clock = new ManualClock(start);
        var provider = new ProviderDouble();
        var gateway = new BankIntegration(provider, clock);
        var payments = new Payments(clock, defect);
        payments.OnBookingCreated(Guid.NewGuid(), paymentId);
        Pump(payments, gateway);
        payments.OnTripCompleted(Guid.NewGuid(), paymentId);
        Pump(payments, gateway);
        return (clock, provider, gateway, payments);
    }

    // Провайдер исполняет операции, но ответы теряются, а status не отвечает: исход неизвестен, пока связь не вернётся.
    private static (ManualClock Clock, ProviderDouble Provider, BankIntegration Gateway, Payments Payments)
        Silent(DateTimeOffset start, PaymentsDefect defect)
    {
        var clock = new ManualClock(start);
        var provider = new ProviderDouble { Network = Network.LoseResponse, StatusAvailable = false };
        return (clock, provider, new BankIntegration(provider, clock), new Payments(clock, defect));
    }

    // Заморозка подтверждена, после этого ответы провайдера теряются, а status не отвечает.
    private static (ManualClock Clock, ProviderDouble Provider, BankIntegration Gateway, Payments Payments)
        HeldThenSilent(DateTimeOffset start, string paymentId, PaymentsDefect defect)
    {
        var clock = new ManualClock(start);
        var provider = new ProviderDouble();
        var gateway = new BankIntegration(provider, clock);
        var payments = new Payments(clock, defect);
        payments.OnBookingCreated(Guid.NewGuid(), paymentId);
        Pump(payments, gateway);                       // PaymentHeld
        provider.Network = Network.LoseResponse;
        provider.StatusAvailable = false;
        return (clock, provider, gateway, payments);
    }

    // Срок неизвестного исхода истёк: шлюз ещё раз спросил status без ответа, Payments открыл разбор unknown_timeout.
    private static void Overdue((ManualClock Clock, ProviderDouble Provider, BankIntegration Gateway, Payments Payments) run,
        TimeSpan delay)
    {
        run.Clock.Advance(delay);
        PumpRetries(run.Payments, run.Gateway);
        run.Payments.ReviewOverdueUnknowns();
    }

    // Связь с провайдером вернулась: плановый status даёт поздние определённые ответы.
    private static void Reconnect((ManualClock Clock, ProviderDouble Provider, BankIntegration Gateway, Payments Payments) run)
    {
        run.Provider.Network = Network.Ok;
        run.Provider.StatusAvailable = true;
        PumpRetries(run.Payments, run.Gateway);
    }

    // Долг после поездки: заморозка есть, списание после поездки отклонено, дежурный закрыл разбор как debt.
    private static void DebtAfterDeclinedCapture(Payments payments, BankIntegration gateway, ProviderDouble provider,
        PassengerDebts debts, string paymentId, string passengerId)
    {
        payments.OnBookingCreated(Guid.NewGuid(), paymentId);
        Pump(payments, gateway);                       // PaymentHeld
        provider.DeclinedOperations.Add("capture");
        payments.OnTripCompleted(Guid.NewGuid(), paymentId);
        Pump(payments, gateway);                       // разбор capture_declined
        provider.DeclinedOperations.Clear();
        payments.ResolveReview(paymentId, "debt");     // сумма не ниже порога города: долг
        debts.OnReviewResolved(Guid.NewGuid(), passengerId, paymentId, "debt");
    }

    // Модель доставки: команды из outbox Payments уходят шлюзу, результаты возвращаются в Payments.
    private static void Pump(Payments payments, BankIntegration gateway)
    {
        while (payments.Outbox.TryDequeue(out var command))
            if (gateway.Handle(command) is { } result) payments.OnResult(result);
    }

    private static void PumpRetries(Payments payments, BankIntegration gateway)
    {
        foreach (var result in gateway.RetryUnknown()) payments.OnResult(result);
        Pump(payments, gateway);
    }
}
