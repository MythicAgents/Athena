using Agent.Models;

namespace Agent.Interfaces
{
    public sealed record ProfileSwitchDecision(
        bool Success,
        ProfileSwitchOutput? Output = null,
        IProfile? ProfileToStop = null,
        string? Error = null,
        string? ErrorCode = null);

    public interface IProfileController
    {
        IReadOnlyList<ProfileStatusOutput> GetProfiles();
        ProfileSwitchDecision PrepareProfileSwitch(string selector);
    }
}
