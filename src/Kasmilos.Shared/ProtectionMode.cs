namespace Kasmilos.Shared;

/// <summary>
/// Protection mode: Soft allows configurable timers and timed unlock; Hard fixes
/// the limits and only allows disabling via the emergency captcha.
/// </summary>
public enum ProtectionMode
{
    Soft,
    Hard
}
