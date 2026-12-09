using System;
using ProxyStarter.App.Models;

namespace ProxyStarter.App.Services;

/// <summary>
/// Holds the active VPN split-tunnel policy shared with ConfigWriter,
/// SingBoxConfigWriter, and SystemProxyService without introducing circular DI dependencies.
/// </summary>
public sealed class VpnRoutingState
{
    private readonly object _sync = new();
    private VpnRoutingPolicy? _activePolicy;

    public event EventHandler<VpnRoutingPolicy?>? ActivePolicyChanged;

    public VpnRoutingPolicy? ActivePolicy
    {
        get
        {
            lock (_sync)
            {
                return _activePolicy;
            }
        }
    }

    public void SetActivePolicy(VpnRoutingPolicy? policy)
    {
        lock (_sync)
        {
            _activePolicy = policy;
        }

        ActivePolicyChanged?.Invoke(this, policy);
    }
}
