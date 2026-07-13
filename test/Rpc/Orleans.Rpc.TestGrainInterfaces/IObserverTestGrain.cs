using System.Threading.Tasks;
using Orleans;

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
