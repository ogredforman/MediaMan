using System.Net;
using MediaMan.Core.Modules;

namespace MediaMan.Fakes;

/// <summary>An <see cref="INetworkInterfaces"/> with adapters tests add, remove and change, for kill-switch tests (SPEC §10.4).</summary>
public sealed class FakeNetworkInterfaces : INetworkInterfaces
{
    private readonly Lock _gate = new();
    private readonly List<NetInterface> _adapters = [];

    public IReadOnlyList<NetInterface> List()
    {
        lock (_gate)
        {
            return [.. _adapters];
        }
    }

    public NetInterface? Get(string id)
    {
        lock (_gate)
        {
            return _adapters.Find(a => a.Id == id) is { IsUp: true } adapter ? adapter : null;
        }
    }

    /// <summary>Adds the adapter, or replaces the one with the same id.</summary>
    public FakeNetworkInterfaces Set(NetInterface adapter)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        lock (_gate)
        {
            var index = _adapters.FindIndex(a => a.Id == adapter.Id);
            if (index >= 0)
            {
                _adapters[index] = adapter;
            }
            else
            {
                _adapters.Add(adapter);
            }
        }

        return this;
    }

    /// <summary>Adds (or replaces) an up adapter with one address.</summary>
    public FakeNetworkInterfaces Set(string id, string name, string address) =>
        Set(new NetInterface(id, name, true, [IPAddress.Parse(address)]));

    public void Remove(string id)
    {
        lock (_gate)
        {
            _adapters.RemoveAll(a => a.Id == id);
        }
    }

    public void SetUp(string id, bool isUp) => Change(id, a => a with { IsUp = isUp });

    public void SetAddresses(string id, params IPAddress[] addresses) => Change(id, a => a with { Addresses = addresses });

    private void Change(string id, Func<NetInterface, NetInterface> change)
    {
        lock (_gate)
        {
            var index = _adapters.FindIndex(a => a.Id == id);
            if (index < 0)
            {
                throw new KeyNotFoundException($"No adapter '{id}'.");
            }

            _adapters[index] = change(_adapters[index]);
        }
    }
}
