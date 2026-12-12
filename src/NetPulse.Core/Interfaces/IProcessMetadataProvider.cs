using NetPulse.Core.Models;

namespace NetPulse.Core.Interfaces;

public interface IProcessMetadataProvider
{
    ProcessMetadata Resolve(int pid);
    ProcessMetadata ResolveFromPath(string exePath);
}
