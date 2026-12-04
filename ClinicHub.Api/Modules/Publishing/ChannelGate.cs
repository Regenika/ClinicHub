using System.Collections.Concurrent;

namespace ClinicHub.Api.Modules.Publishing;

/// <summary>
/// Один канал — одна работа с площадкой за раз: публикация, сбор статистики или ручная проверка.
/// Иначе две задачи одновременно продлят токен VK ID одним и тем же refresh-токеном: он одноразовый, вторая получит отказ —
/// пост не выйдет, а исправный канал пометится «подключите заново».
/// Вошедший перечитывает канал из базы: в нём может лежать токен, который только что продлил сосед.
/// </summary>
public sealed class ChannelGate
{
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _gates = new();

    /// <summary>Дождаться своей очереди к каналу. Очередь освобождается, когда результат освобождён (using).</summary>
    public async Task<IDisposable> EnterAsync(int channelId, CancellationToken ct)
    {
        var gate = _gates.GetOrAdd(channelId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        return new Turn(gate);
    }

    private sealed class Turn(SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                gate.Release();
        }
    }
}

/// <summary>
/// «Обновить сейчас» на странице статистики: просит фоновую задачу собрать всё немедленно и даёт дождаться конца сбора.
/// Сам запрос панели площадки не опрашивает: если он оборвётся на полпути, продление токена ВКонтакте не должно потеряться.
/// </summary>
public sealed class PublishingStatsSignal
{
    private readonly object _sync = new();
    private TaskCompletionSource _requested = New();
    private TaskCompletionSource _finished = New();

    private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Попросить сбор. Задача завершится, когда закончится сбор, начатый после этой просьбы.</summary>
    public Task RequestAsync()
    {
        lock (_sync)
        {
            _requested.TrySetResult();
            return _finished.Task;
        }
    }

    /// <summary>
    /// Попросить сбор и подождать его не дольше wait. false — не дождались: площадки отвечают медленно, сбор ещё идёт.
    /// </summary>
    public async Task<bool> RequestAndWaitAsync(TimeSpan wait, CancellationToken ct)
    {
        var finished = RequestAsync();
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var first = await Task.WhenAny(finished, Task.Delay(wait, timer.Token));
        timer.Cancel(); // таймер больше не нужен
        ct.ThrowIfCancellationRequested();
        return first == finished;
    }

    /// <summary>Фоновая задача ждёт просьбы, но не дольше timeout. true — попросили.</summary>
    public async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        Task requested;
        lock (_sync)
            requested = _requested.Task;
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var first = await Task.WhenAny(requested, Task.Delay(timeout, timer.Token));
        timer.Cancel(); // таймер больше не нужен
        ct.ThrowIfCancellationRequested();
        return first == requested;
    }

    /// <summary>
    /// Фоновая задача начинает сбор по просьбе. Возвращает то, что нужно завершить по окончании сбора;
    /// просьбы, пришедшие позже, относятся уже к следующему сбору.
    /// </summary>
    public TaskCompletionSource Begin()
    {
        lock (_sync)
        {
            var finished = _finished;
            _requested = New();
            _finished = New();
            return finished;
        }
    }
}
