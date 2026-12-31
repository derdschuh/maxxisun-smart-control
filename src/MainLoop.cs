using System.Collections.Concurrent;

namespace SmartControl;

/// <summary>
/// Ein einziger Thread, auf dem alles rechnet. Der Kern stammt aus einem Windows-Programm und ist darauf ausgelegt,
/// dass nie zwei Dinge gleichzeitig laufen. Webanfragen reihen sich hier ein, statt überall Sperren zu brauchen.
/// </summary>
public sealed class MainLoop : SynchronizationContext, IDisposable
{
    private readonly BlockingCollection<(SendOrPostCallback, object?)> _queue = new();
    private readonly Action<Exception> _onError;

    public MainLoop(Action<Exception> onError)
    {
        _onError = onError;
        new Thread(() =>
        {
            SetSynchronizationContext(this);
            foreach (var (call, state) in _queue.GetConsumingEnumerable())
                try { call(state); }
                catch (Exception ex) { _onError(ex); }
        }) { IsBackground = true, Name = "Hauptschleife" }.Start();
    }

    public override void Post(SendOrPostCallback d, object? state) { if (!_queue.IsAddingCompleted) _queue.Add((d, state)); }
    public override void Send(SendOrPostCallback d, object? state) => throw new NotSupportedException();
    public override SynchronizationContext CreateCopy() => this;

    public Task<T> Run<T>(Func<Task<T>> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(async _ =>
        {
            try { done.SetResult(await work()); }
            catch (Exception ex) { done.SetException(ex); }
        }, null);
        return done.Task;
    }

    public Task<T> Run<T>(Func<T> work) => Run(() => Task.FromResult(work()));

    /// <summary>Ruft <paramref name="work"/> regelmäßig auf. Ein Fehler beendet die Wiederholung nicht.</summary>
    public void Every(TimeSpan interval, Func<Task> work) => Post(async _ =>
    {
        while (!_queue.IsAddingCompleted)
        {
            try { await work(); }
            catch (Exception ex) { _onError(ex); }
            await Task.Delay(interval);
        }
    }, null);

    public void Dispose() => _queue.CompleteAdding();
}
