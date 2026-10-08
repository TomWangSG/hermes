namespace Hermes.Modules.Distribution;

/// <summary>
/// Which environments divert mail to the test address, and which insist on it.
/// </summary>
/// <remarks>
/// <para>
/// One place so the send path and the Admin screen cannot disagree. The send path is
/// the guard that matters; the screen only uses this to decide what to render.
/// </para>
/// <para>
/// Testing is the one environment where the redirect is <b>required</b>. It runs against
/// the pilot Syteline database, whose contacts are real customers', and testers send
/// from it on purpose - so with no address set, a send is refused rather than falling
/// back to the configured recipients. Local and Development only <i>allow</i> it, so a
/// developer can still exercise a real send. Staging and Production never redirect: a
/// stray address there would divert real customer documents.
/// </para>
/// </remarks>
public static class EmailRedirectPolicy
{
    public static bool IsAllowed(IHostEnvironment environment) =>
        environment.IsEnvironment("Local")
        || environment.IsDevelopment()
        || IsRequired(environment);

    public static bool IsRequired(IHostEnvironment environment) =>
        environment.IsEnvironment("Testing");

    /// <summary>Shown wherever a send is refused for want of an address.</summary>
    public static string MissingMessage(IHostEnvironment environment) =>
        $"{environment.EnvironmentName} only sends to the test email address, and none is set. "
        + "An administrator can set one on the Admin page's Test Email tab.";
}
