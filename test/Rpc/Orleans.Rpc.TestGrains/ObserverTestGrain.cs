using System.Collections.Generic;
using System.Threading.Tasks;
using Granville.Rpc.TestGrainInterfaces;
using Orleans;

namespace Granville.Rpc.TestGrains;

public sealed class ObserverTestGrain : Grain, IObserverTestGrain
{
    private readonly List<IObserverTestObserver> _observers = new();

    public Task Subscribe(IObserverTestObserver observer)
    {
        if (!_observers.Contains(observer))
        {
            _observers.Add(observer);
        }

        return Task.CompletedTask;
    }

    public Task Unsubscribe(IObserverTestObserver observer)
    {
        _observers.Remove(observer);
        return Task.CompletedTask;
    }

    public Task<int> GetSubscriptionCount() => Task.FromResult(_observers.Count);

    public Task Notify(int value)
    {
        foreach (var observer in _observers.ToArray())
        {
            observer.OnNext(value);
        }

        return Task.CompletedTask;
    }

    public Task NotifyMany(int firstValue, int count)
    {
        for (var value = firstValue; value < firstValue + count; value++)
        {
            foreach (var observer in _observers.ToArray())
            {
                observer.OnNext(value);
            }
        }

        return Task.CompletedTask;
    }

    public Task NotifyWithDeliveryModes(int value)
    {
        foreach (var observer in _observers.ToArray())
        {
            observer.OnUnreliable(value);
            observer.OnReliable(value);
            observer.OnNext(value);
        }

        return Task.CompletedTask;
    }
}
