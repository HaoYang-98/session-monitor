using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using BrimDeck.Core;

namespace BrimDeck.Native;

internal sealed class RemoteSshPasswords(IProviderSecrets store)
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, string> _session = [];
    public string Read(Guid id)
    {
        lock (_gate)
        {
            if (_session.TryGetValue(id, out var value)) return value;
            try { return store.Read(id); }
            catch (Exception ex) when (ex is IOException or CryptographicException or JsonException or UnauthorizedAccessException or FormatException) { return ""; }
        }
    }
    public void Save(Guid id, string value, bool remember)
    {
        lock (_gate)
        {
            if (remember) store.Write(id, value); else store.Delete(id);
            _session[id] = value;
        }
    }
    public void Forget(Guid id)
    {
        lock (_gate) { store.Delete(id); _session.Remove(id); }
    }
}
