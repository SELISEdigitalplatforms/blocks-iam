namespace Iam.DomainService.Services
{
    /// <summary>
    /// The device and IP address of the current request, as the sign-in audit records them. Declared here,
    /// implemented in Authentication.DomainService (which holds the device detector and the IP helper),
    /// for the same reason as <see cref="IFailedLoginTracker"/>.
    /// </summary>
    public interface IRequestClientInfoProvider
    {
        RequestClientInfo GetCurrent();
    }

    /// <param name="DeviceInformation">"Browser, OS, Device" with empty parts left out; empty when unknown.</param>
    /// <param name="IpAddress">The client address of the audit record; empty when unknown.</param>
    public sealed record RequestClientInfo(string DeviceInformation, string IpAddress)
    {
        public static readonly RequestClientInfo Empty = new(string.Empty, string.Empty);
    }
}
