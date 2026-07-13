using System.Collections.Generic;
using System.Threading.Tasks;
using Granville.Rpc.TestGrainInterfaces;
using Orleans;

namespace Granville.Rpc.TestGrains;

public sealed class ObserverRoundTripTestGrain : Grain, IObserverRoundTripTestGrain
{
    private readonly List<IObserverRoundTripTestObserver> _observers = new();

    public Task Subscribe(IObserverRoundTripTestObserver observer)
    {
        if (!_observers.Contains(observer))
        {
            _observers.Add(observer);
        }

        return Task.CompletedTask;
    }

    public Task AwaitTask(IObserverRoundTripTestObserver observer, int value)
        => observer.Acknowledge(value);

    public Task<string> AwaitEcho(IObserverRoundTripTestObserver observer, string value)
        => observer.Echo(value);

    public Task AwaitThrow(IObserverRoundTripTestObserver observer, string message)
        => observer.Throw(message);

    public Task AwaitOneWay(IObserverRoundTripTestObserver observer, int value)
        => observer.OneWay(value);

    public Task AwaitValueTask(IObserverRoundTripTestObserver observer, int value)
        => observer.ValueTaskAcknowledge(value).AsTask();

    public Task<string> AwaitValueTaskEcho(IObserverRoundTripTestObserver observer, string value)
        => observer.ValueTaskEcho(value).AsTask();

    public Task AwaitFirstSubscribedTask(int value)
        => _observers[0].Acknowledge(value);
}
