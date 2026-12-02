namespace DraCode.KoboldLair.Server.Auth;

/// <summary>
/// The daemon loopback bypass switch (TASK-032), bound from <c>Authentication:Daemon</c>. Program.cs copies it onto
/// Birko's <c>BirkoSecurityOptions.LoopbackBypass</c>, whose middleware decides per request from the addresses the
/// server actually bound (TASK-111).
/// </summary>
public class DaemonAuthOptions
{
    /// <summary>
    /// When true and every bound address is loopback, a request without a token runs as a "*"-permission principal.
    /// Any other bound address enforces the token. Default: false.
    /// </summary>
    public bool LoopbackBypass { get; set; }
}
