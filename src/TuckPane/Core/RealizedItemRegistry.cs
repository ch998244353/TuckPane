namespace TuckPane.Core;

internal sealed class RealizedItemRegistry<THost> where THost : class
{
    private readonly Dictionary<string, THost> _hosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<THost, string> _identities = new(ReferenceEqualityComparer.Instance);

    internal int Count => _hosts.Count;

    internal void CopyHostsTo(List<THost> destination)
    {
        destination.Clear();
        foreach (THost host in _identities.Keys) destination.Add(host);
    }

    internal void Register(string identity, THost host)
    {
        if (_identities.TryGetValue(host, out string? previousIdentity))
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(previousIdentity, identity)) return;
            _hosts.Remove(previousIdentity);
        }
        if (_hosts.TryGetValue(identity, out THost? previousHost)) _identities.Remove(previousHost);
        _hosts[identity] = host;
        _identities[host] = identity;
    }

    internal void Unregister(THost host)
    {
        if (_identities.Remove(host, out string? identity)) _hosts.Remove(identity);
    }

    internal bool TryGet(string identity, out THost host)
    {
        if (_hosts.TryGetValue(identity, out THost? candidate))
        {
            host = candidate;
            return true;
        }
        host = null!;
        return false;
    }
}
