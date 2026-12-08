using WinFormsApp1.Models;

namespace WinFormsApp1.Services;

// Бизнес-правила вынесены из интерфейса; проверки выполняются до изменения данных.
public sealed class BusinessService(DataManager data)
{
    public decimal CalculatePrice(Tariff tariff, int quantity)
    {
        if (quantity <= 0) throw new ArgumentException("Количество должно быть больше нуля.");
        if (tariff.Price < 0) throw new ArgumentException("Цена не может быть отрицательной.");
        if (DateTime.Today < tariff.ValidFrom.Date || DateTime.Today > tariff.ValidTo.Date)
            throw new InvalidOperationException("Тариф не действует на текущую дату.");
        return tariff.Price * quantity;
    }

    public Sale CreateSale(Guid clientId, Guid tariffId, int quantity,
        Guid? sessionId)
    {
        var client = data.Clients.FirstOrDefault(x => x.Id == clientId)
            ?? throw new InvalidOperationException("Клиент не найден.");
        var tariff = data.Tariffs.FirstOrDefault(x => x.Id == tariffId)
            ?? throw new InvalidOperationException("Тариф не найден.");
        var service = data.Services.FirstOrDefault(x => x.Id == tariff.ServiceId)
            ?? throw new InvalidOperationException("Услуга для выбранного тарифа не найдена.");

        if (!client.IsActive) throw new InvalidOperationException("Клиент неактивен.");
        if (client.Category != tariff.ClientCategory)
            throw new InvalidOperationException("Категория клиента не соответствует категории выбранного тарифа.");
        if (quantity <= 0) throw new ArgumentException("Количество должно быть положительным.");
        if (service.Type == ServiceType.Абонемент && tariff.ValidityMonths <= 0)
            throw new InvalidOperationException("Срок действия абонемента в тарифе должен быть положительным.");

        decimal total = CalculatePrice(tariff, quantity);
        Session? selectedSession = null;
        if (service.Type == ServiceType.РазовоеПосещение)
        {
            if (sessionId is null) throw new InvalidOperationException("Для разового билета следует выбрать сеанс.");
            selectedSession = data.Sessions.FirstOrDefault(x => x.Id == sessionId.Value)
                ?? throw new InvalidOperationException("Сеанс не найден.");
            if (selectedSession.Date.Date < DateTime.Today)
                throw new InvalidOperationException("Нельзя продать билет на прошедший сеанс.");
            if (selectedSession.PoolId != service.PoolId)
                throw new InvalidOperationException("Сеанс проводится не в том бассейне, который указан в услуге.");
            int reserved = data.Tickets.Count(t => t.SessionId == selectedSession.Id && !t.IsCancelled);
            if (reserved + quantity > selectedSession.Capacity)
                throw new InvalidOperationException("На сеансе недостаточно свободных мест.");
        }

        var sale = new Sale
        {
            ClientId = clientId,
            Items = [new SaleItem { ServiceId = service.Id, TariffId = tariff.Id, Quantity = quantity, Price = tariff.Price }],
            Total = total
        };
        data.Sales.Add(sale);
        // Продажа не считается оплаченной до отдельной регистрации фактического платежа.
        if (service.Type == ServiceType.РазовоеПосещение)
        {
            for (int i = 0; i < quantity; i++)
                data.Tickets.Add(new Ticket
                {
                    Number = $"T-{DateTime.Now:yyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..4]}",
                    ClientId = client.Id, SessionId = selectedSession!.Id, SaleId = sale.Id
                });
        }
        else
        {
            for (int i = 0; i < quantity; i++)
                data.Subscriptions.Add(new Subscription
                {
                    Number = $"A-{DateTime.Now:yyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..4]}",
                    ClientId = client.Id, ServiceId = service.Id, SaleId = sale.Id,
                    ValidFrom = DateTime.Today,
                    ValidTo = DateTime.Today.AddMonths(tariff.ValidityMonths),
                    InitialVisits = tariff.VisitsIncluded
                });
        }
        data.SaveAll();
        return sale;
    }

    public Payment RegisterPayment(Guid saleId, PaymentMethod method, decimal? amount = null)
    {
        var sale = data.Sales.FirstOrDefault(s => s.Id == saleId && s.Status == SaleStatus.Оформлена)
            ?? throw new InvalidOperationException("Активная продажа не найдена.");
        decimal paid = data.Payments.Where(p => p.SaleId == saleId && p.Status == PaymentStatus.Оплачен).Sum(p => p.Amount);
        decimal value = amount ?? (sale.Total - paid);
        if (value <= 0 || paid + value > sale.Total)
            throw new InvalidOperationException("Сумма платежа должна быть положительной и не превышать остаток к оплате.");
        var payment = new Payment { SaleId = saleId, Amount = value, Method = method, Status = PaymentStatus.Оплачен };
        data.Payments.Add(payment);
        data.SaveAll();
        return payment;
    }

    public Payment RegisterRefund(Guid paymentId, decimal? amount = null)
    {
        var original = data.Payments.FirstOrDefault(p => p.Id == paymentId && p.Status == PaymentStatus.Оплачен)
            ?? throw new InvalidOperationException("Оплаченный платёж не найден.");
        decimal alreadyRefunded = Math.Abs(data.Payments.Where(p => p.OriginalPaymentId == original.Id && p.Status == PaymentStatus.Возврат)
            .Sum(p => p.Amount));
        decimal value = amount ?? (original.Amount - alreadyRefunded);
        if (value <= 0 || alreadyRefunded + value > original.Amount)
            throw new InvalidOperationException("Сумма возврата превышает сумму исходного платежа.");
        var refund = new Payment
        {
            SaleId = original.SaleId, OriginalPaymentId = original.Id, Amount = -value, Method = original.Method,
            Status = PaymentStatus.Возврат, Date = DateTime.Now
        };
        data.Payments.Add(refund);
        data.SaveAll();
        return refund;
    }

    public Visit RegisterTicketVisit(string number, Guid sessionId, string employeeName)
    {
        var ticket = data.Tickets.FirstOrDefault(x => x.Number.Equals(number.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("Билет с таким номером не найден.");
        var session = data.Sessions.FirstOrDefault(s => s.Id == sessionId)
            ?? throw new InvalidOperationException("Сеанс не найден.");
        if (!ticket.CanEnter(session, DateTime.Today))
            throw new InvalidOperationException("Билет аннулирован, уже использован или оформлен на другой сеанс.");
        if (session.Date.Date != DateTime.Today)
            throw new InvalidOperationException("Отметить посещение можно только в день сеанса.");
        ticket.IsUsed = true;
        var visit = new Visit { ClientId = ticket.ClientId, SessionId = sessionId, TicketId = ticket.Id, EmployeeName = employeeName };
        data.Visits.Add(visit); data.SaveAll(); return visit;
    }

    public Visit RegisterSubscriptionVisit(string number, Guid sessionId, string employeeName)
    {
        var subscription = data.Subscriptions.FirstOrDefault(x => x.Number.Equals(number.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("Абонемент с таким номером не найден.");
        var session = data.Sessions.FirstOrDefault(s => s.Id == sessionId)
            ?? throw new InvalidOperationException("Сеанс не найден.");
        if (!subscription.CanEnter(session, DateTime.Today))
            throw new InvalidOperationException("Абонемент недействителен, аннулирован или закончились посещения.");
        if (session.Date.Date != DateTime.Today)
            throw new InvalidOperationException("Отметить посещение можно только в день сеанса.");
        var service = data.Services.FirstOrDefault(s => s.Id == subscription.ServiceId)
            ?? throw new InvalidOperationException("Услуга абонемента не найдена.");
        if (service.PoolId != session.PoolId)
            throw new InvalidOperationException("Абонемент действует для другого бассейна.");
        if (data.Visits.Any(v => v.SubscriptionId == subscription.Id && v.SessionId == session.Id))
            throw new InvalidOperationException("Посещение по этому абонементу на данный сеанс уже зарегистрировано.");
        int occupied = data.Tickets.Count(t => t.SessionId == session.Id && !t.IsCancelled) +
            data.Visits.Count(v => v.SessionId == session.Id && v.SubscriptionId.HasValue);
        if (occupied >= session.Capacity)
            throw new InvalidOperationException("Вместимость сеанса исчерпана.");
        subscription.UsedVisits++;
        var visit = new Visit { ClientId = subscription.ClientId, SessionId = sessionId, SubscriptionId = subscription.Id, EmployeeName = employeeName };
        data.Visits.Add(visit); data.SaveAll(); return visit;
    }

    public decimal GetRevenue(DateTime from, DateTime to) =>
        data.Payments.Where(p => p.Date.Date >= from.Date && p.Date.Date <= to.Date)
            .Sum(p => p.Status == PaymentStatus.Возврат ? -Math.Abs(p.Amount) : p.Status == PaymentStatus.Оплачен ? p.Amount : 0m);
}
