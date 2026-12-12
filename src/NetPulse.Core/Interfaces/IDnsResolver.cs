namespace NetPulse.Core.Interfaces;

public interface IDnsResolver
{
    string? TryGetCached(string ipAddress);
    Task<string> ResolveAsync(string ipAddress, CancellationToken ct = default);
}
