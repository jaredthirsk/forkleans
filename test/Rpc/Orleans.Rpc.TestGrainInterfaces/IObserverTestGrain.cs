using System.Threading.Tasks;
using Orleans;
using Orleans.Concurrency;

namespace Granville.Rpc.TestGrainInterfaces;

public interface IObserverTestObserver : IGrainObserver
{
    void OnNext(int value);

    [RpcMethod(DeliveryMode = RpcDeliveryMode.Unreliable)]
    void OnUnreliable(int value);

    [RpcMethod(DeliveryMode = RpcDeliveryMode.Reliable)]
    void OnReliable(int value);
}

public interface IObserverTestGrain : IGrainWithStringKey
{
    Task Subscribe(IObserverTestObserver observer);

    Task Unsubscribe(IObserverTestObserver observer);

    Task<int> GetSubscriptionCount();

    Task Notify(int value);

    Task NotifyMany(int firstValue, int count);

    Task NotifyWithDeliveryModes(int value);
}

public interface IObserverRoundTripTestObserver : IGrainObserver
{
    Task Acknowledge(int value);

    Task<string> Echo(string value);

    Task Throw(string message);

    [OneWay]
    Task OneWay(int value);

    ValueTask ValueTaskAcknowledge(int value);

    ValueTask<string> ValueTaskEcho(string value);
}

public interface IObserverRoundTripTestGrain : IGrainWithStringKey
{
    Task Subscribe(IObserverRoundTripTestObserver observer);

    Task AwaitTask(IObserverRoundTripTestObserver observer, int value);

    Task<string> AwaitEcho(IObserverRoundTripTestObserver observer, string value);

    Task AwaitThrow(IObserverRoundTripTestObserver observer, string message);

    Task AwaitOneWay(IObserverRoundTripTestObserver observer, int value);

    Task AwaitValueTask(IObserverRoundTripTestObserver observer, int value);

    Task<string> AwaitValueTaskEcho(IObserverRoundTripTestObserver observer, string value);

    Task AwaitFirstSubscribedTask(int value);
}
