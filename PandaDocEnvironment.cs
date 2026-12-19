namespace PandaDocDotNetSDK
{

    /// <summary>
    /// Which published quota table to enforce.
    /// Sandbox keys share 10 requests per minute across every endpoint.
    /// Production limits are per endpoint.
    /// </summary>
    public enum PandaDocEnvironment
    {

        Sandbox = 0,

        Production = 1

    }

}
