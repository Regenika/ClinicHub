using ClinicHub.Api.Data;
using ClinicHub.Api.Endpoints;
using ClinicHub.Api.Modules.Messaging.Scenarios;
using ClinicHub.Api.Services;
using ClinicHub.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace ClinicHub.Api.Tests;

/// <summary>
/// Изменение текста действующей рассылки: отправленное остаётся, остальное уходит новой версией, старая — «изменена».
/// И правка текста автоматических рассылок (сценариев). База в памяти, пациенты вымышленные.
/// </summary>
public sealed class RequestTextChangeTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
    private readonly ClinicHubDbContext _db;
    private readonly Patient _anna, _boris, _vera;

    public RequestTextChangeTests()
    {
        _db = new ClinicHubDbContext(new DbContextOptionsBuilder<ClinicHubDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        _anna = new Patient { FullName = "Тестова Анна", Phone = "+79990000021", IsSubscribed = true };
        _boris = new Patient { FullName = "Тестов Борис", Phone = "+79990000022", IsSubscribed = true };
        _vera = new Patient { FullName = "Тестова Вера", Phone = "+79990000023", IsSubscribed = true };
        _db.Patients.AddRange(_anna, _boris, _vera);
        _db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    /// <summary>Анне уже ушло, Борис стоит в очереди (телефону не выдан), Вере сообщение уже выдано телефону.</summary>
    private SmsRequest AddRunning(RequestStatus status = RequestStatus.Sending)
    {
        var request = new SmsRequest
        {
            Type = RequestType.Mass, Purpose = MessagePurpose.Service, Title = "Перенос приёма", Status = status,
            SendMode = SendMode.Now, TextTemplate = "{Имя}, старый текст",
        };
        RequestRecipient Rec(Patient p, RecipientStatus st) => new()
        {
            PatientId = p.Id, Phone = p.Phone, MessageText = p.FullName + ", старый текст", SmsSegments = 1, SendAfter = Now.AddMinutes(-5), Status = st,
            SentAt = st == RecipientStatus.Sent ? Now.AddMinutes(-1) : null,
        };
        request.Recipients.Add(Rec(_anna, RecipientStatus.Sent));
        request.Recipients.Add(Rec(_boris, RecipientStatus.Scheduled));
        request.Recipients.Add(Rec(_vera, RecipientStatus.Scheduled));
        _db.SmsRequests.Add(request);
        _db.SaveChanges();

        _db.SmsQueue.Add(new SmsQueueItem { RecipientId = request.Recipients[1].Id, Status = QueueItemStatus.Pending });
        _db.SmsQueue.Add(new SmsQueueItem { RecipientId = request.Recipients[2].Id, Status = QueueItemStatus.Assigned });
        _db.SaveChanges();
        return request;
    }

    [Fact]
    public async Task Неотправленное_уходит_новой_версией_а_старая_помечается_изменённой()
    {
        var old = AddRunning();

        var (result, error) = await RequestsEndpoints.ChangeTextAsync(_db, old.Id, "{Имя}, новый текст", 1, Now, default);

        Assert.Null(error);
        Assert.Equal(1, result!.Moved);
        Assert.Equal(1, result.AlreadyOnPhones);

        var was = await _db.SmsRequests.Include(r => r.Recipients).AsNoTracking().SingleAsync(r => r.Id == old.Id);
        var next = await _db.SmsRequests.Include(r => r.Recipients).AsNoTracking().SingleAsync(r => r.Id == result.NewId);

        Assert.Equal(RequestStatus.Edited, was.Status);
        Assert.Equal(next.Id, was.ReplacedById);
        Assert.Equal(Now, was.ReplacedAt);
        Assert.Equal(old.Id, next.PreviousVersionId);

        // Отправленное и выданное телефону остались как были.
        Assert.Equal(RecipientStatus.Sent, was.Recipients.Single(r => r.PatientId == _anna.Id).Status);
        Assert.Equal(RecipientStatus.Scheduled, was.Recipients.Single(r => r.PatientId == _vera.Id).Status);
        // Ждавший — в старой версии «текст изменён», в новой — с новым текстом.
        var moved = was.Recipients.Single(r => r.PatientId == _boris.Id);
        Assert.Equal(RecipientStatus.Replaced, moved.Status);
        Assert.Contains($"№{next.Id}", moved.SkipReason);

        var fresh = Assert.Single(next.Recipients);
        Assert.Equal(_boris.Id, fresh.PatientId);
        Assert.Equal("Тестов Борис, новый текст", fresh.MessageText);
        Assert.Equal(RecipientStatus.Pending, fresh.Status);
        Assert.Equal(RequestStatus.Approved, next.Status);
        Assert.Equal(MessagePurpose.Service, next.Purpose);
        Assert.Equal("{Имя}, новый текст", next.TextTemplate);

        // Задача в очереди старым текстом снята, выданная телефону — нет.
        var queue = await _db.SmsQueue.AsNoTracking().ToListAsync();
        Assert.DoesNotContain(queue, q => q.RecipientId == moved.Id);
        Assert.Contains(queue, q => q.Status == QueueItemStatus.Assigned);
    }

    [Fact]
    public async Task Рассылка_на_паузе_остаётся_на_паузе_в_новой_версии()
    {
        var old = AddRunning(RequestStatus.Paused);
        var (result, _) = await RequestsEndpoints.ChangeTextAsync(_db, old.Id, "Новый текст", null, Now, default);
        Assert.Equal(RequestStatus.Paused, (await _db.SmsRequests.FindAsync(result!.NewId))!.Status);
    }

    [Fact]
    public async Task Изменённую_второй_раз_не_меняем_а_просим_менять_новую_версию()
    {
        var old = AddRunning();
        var (first, _) = await RequestsEndpoints.ChangeTextAsync(_db, old.Id, "Второй текст", null, Now, default);
        var (_, error) = await RequestsEndpoints.ChangeTextAsync(_db, old.Id, "Третий текст", null, Now, default);
        Assert.Contains($"№{first!.NewId}", error);

        // Новую версию изменить можно — получится третья.
        var (third, error3) = await RequestsEndpoints.ChangeTextAsync(_db, first.NewId, "Третий текст", null, Now, default);
        Assert.Null(error3);
        Assert.Equal(first.NewId, (await _db.SmsRequests.FindAsync(third!.NewId))!.PreviousVersionId);
    }

    [Theory]
    [InlineData(RequestStatus.Sent)]
    [InlineData(RequestStatus.Partial)]
    [InlineData(RequestStatus.Rejected)]
    public async Task Законченную_рассылку_изменить_нельзя(RequestStatus status)
    {
        var old = AddRunning(status);
        var (result, error) = await RequestsEndpoints.ChangeTextAsync(_db, old.Id, "Новый текст", null, Now, default);
        Assert.Null(result);
        Assert.NotNull(error);
        Assert.Equal(status, (await _db.SmsRequests.FindAsync(old.Id))!.Status);
    }

    [Fact]
    public async Task Пустой_или_тот_же_текст_не_создаёт_версию()
    {
        var old = AddRunning();
        Assert.NotNull((await RequestsEndpoints.ChangeTextAsync(_db, old.Id, "  ", null, Now, default)).Error);
        Assert.NotNull((await RequestsEndpoints.ChangeTextAsync(_db, old.Id, "{Имя}, старый текст", null, Now, default)).Error);
        Assert.Equal(1, await _db.SmsRequests.CountAsync());
    }

    [Fact]
    public void Отчёт_телефона_не_меняет_статус_изменённой_рассылки()
    {
        var r = new SmsRequest { Status = RequestStatus.Edited };
        r.Recipients.Add(new RequestRecipient { Status = RecipientStatus.Sent });
        r.Recipients.Add(new RequestRecipient { Status = RecipientStatus.Replaced });
        RequestOutcome.Settle(r);
        Assert.Equal(RequestStatus.Edited, r.Status);
    }

    // ── Автоматические: новый текст шага в запланированных напоминаниях ─────

    [Fact]
    public async Task Новый_текст_шага_попадает_в_запланированные_кроме_поправленных_вручную_и_отправленных()
    {
        var s = new CareScenario { Name = "Контроль", Purpose = ScenarioPurpose.Service, Trigger = ScenarioTrigger.VisitCompleted };
        s.Steps.Add(new CareScenarioStep { Order = 1, OffsetDays = 14, SendTime = new TimeSpan(11, 0, 0), Text = "{name}, пора на осмотр" });
        _db.CareScenarios.Add(s);
        _db.SaveChanges();
        var step = s.Steps[0];

        PlannedReminder Add(Patient p, string text, ReminderStatus status = ReminderStatus.Planned)
        {
            var r = new PlannedReminder
            {
                PatientId = p.Id, ScenarioId = s.Id, StepId = step.Id, Kind = ReminderKind.Scenario, Purpose = ScenarioPurpose.Service,
                Text = text, Status = status, DueAt = Now.AddDays(3), EventAt = Now,
            };
            _db.PlannedReminders.Add(r);
            return r;
        }
        var planned = Add(_anna, "Тестова Анна, пора на осмотр");
        var manual = Add(_boris, "Борис, ждём вас в четверг");
        var sent = Add(_vera, "Тестова Вера, пора на осмотр", ReminderStatus.Sent);
        _db.SaveChanges();

        var oldTexts = s.Steps.ToDictionary(x => x.Id, x => x.Text);
        step.Text = "{name}, запишитесь на контрольный осмотр";
        var n = await ScenarioEndpoints.RetextPlannedAsync(_db, s, oldTexts, Now, default);
        _db.SaveChanges();

        Assert.Equal(1, n);
        Assert.Equal("Тестова Анна, запишитесь на контрольный осмотр", planned.Text);
        Assert.Equal("Борис, ждём вас в четверг", manual.Text);
        Assert.Equal("Тестова Вера, пора на осмотр", sent.Text);
    }
}
