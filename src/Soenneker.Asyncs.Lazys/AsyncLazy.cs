using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Asyncs.Lazys.Abstract;

namespace Soenneker.Asyncs.Lazys;

public sealed class AsyncLazy<T> : IAsyncLazy<T>
{
    private readonly object _gate = new();

    private readonly Delegate _factory;

    // Null is empty, the gate marks a factory in progress, and a Task<T> is published.
    private object? _state;

    public AsyncLazy(Func<Task<T>> factory) => _factory = factory ?? throw new ArgumentNullException(nameof(factory));

    public AsyncLazy(Func<CancellationToken, Task<T>> factory) => _factory = factory ?? throw new ArgumentNullException(nameof(factory));

    public AsyncLazy(Func<ValueTask<T>> factory) => _factory = factory ?? throw new ArgumentNullException(nameof(factory));

    public AsyncLazy(Func<CancellationToken, ValueTask<T>> factory) => _factory = factory ?? throw new ArgumentNullException(nameof(factory));

    public bool IsValueCreated => PublishedTask is not null;

    private Task<T>? PublishedTask
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            // The gate is the only non-task marker. Test identity instead of
            // casting every cached read, including reads of derived async tasks.
            object? state = Volatile.Read(ref _state);
            return ReferenceEquals(state, _gate) ? null : Unsafe.As<Task<T>>(state);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Task<T> GetTask(CancellationToken cancellationToken = default)
    {
        Task<T>? task = PublishedTask;
        if (task is not null)
            return task;

        return SlowGetTask(cancellationToken);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private Task<T> SlowGetTask(CancellationToken cancellationToken)
    {
        Task<T>? task = PublishedTask;
        if (task is not null)
            return task;

        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            object? state = Volatile.Read(ref _state);
            if (state is not null)
            {
                if (ReferenceEquals(state, _gate))
                    throw new InvalidOperationException("The lazy factory cannot request its own task.");

                return (Task<T>)state;
            }

            Volatile.Write(ref _state, _gate);
            task = CreateTask(cancellationToken) ?? Task.FromException<T>(new InvalidOperationException("The lazy factory returned a null task."));
            // Reset may have cleared the marker while the synchronous part of the factory ran.
            Interlocked.CompareExchange(ref _state, task, _gate);
            return task;
        }
    }

    private Task<T> CreateTask(CancellationToken cancellationToken)
    {
        try
        {
            return _factory switch
            {
                Func<ValueTask<T>> factory => factory().AsTask(),
                Func<Task<T>> factory => factory(),
                Func<CancellationToken, ValueTask<T>> factory => factory(cancellationToken).AsTask(),
                _ => ((Func<CancellationToken, Task<T>>)_factory)(cancellationToken)
            };
        }
        catch (OperationCanceledException oce)
        {
            // Preserve the token when possible.
            CancellationToken token = oce.CancellationToken.CanBeCanceled ? oce.CancellationToken : cancellationToken;
            if (token.IsCancellationRequested)
                return Task.FromCanceled<T>(token);

            var completion = new TaskCompletionSource<T>();
            completion.SetCanceled(token);
            return completion.Task;
        }
        catch (Exception ex)
        {
            return Task.FromException<T>(ex);
        }
    }

    public TaskAwaiter<T> GetAwaiter() => GetTask()
        .GetAwaiter();

    public void Reset() => Volatile.Write(ref _state, null);

    public bool TryGetCompletedSuccessfully(out T? value)
    {
        Task<T>? task = PublishedTask;

        if (task is null || !task.IsCompletedSuccessfully)
        {
            value = default;
            return false;
        }

        value = task.Result;
        return true;
    }
}
