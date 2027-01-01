using SmartFileAI.Core.Models;

namespace SmartFileAI.Core.Interfaces;

public interface IFileIdentityProvider
{
    FileObjectIdentity GetCurrentIdentity(string path);
}
