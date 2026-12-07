namespace Ubytec.Language.Exceptions
{
    /// <summary>Reports invalid register data.</summary>
    /// <param name="errorCode">Unsigned Ubytec diagnostic code.</param>
    /// <param name="message">Diagnostic message.</param>
    /// <param name="helpLink">Optional reference for further help.</param>
    [CLSCompliant(true)]
    [method: CLSCompliant(false)]
    public class RegisterDataException(ulong errorCode, string message, string? helpLink = null) : UbytecException(errorCode, message, helpLink)
    {
    }
}
