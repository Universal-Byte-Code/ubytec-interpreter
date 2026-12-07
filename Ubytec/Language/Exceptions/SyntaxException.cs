namespace Ubytec.Language.Exceptions
{
    /// <summary>Reports an invalid source or instruction syntax.</summary>
    /// <param name="errorCode">Unsigned Ubytec diagnostic code.</param>
    /// <param name="message">Diagnostic message.</param>
    /// <param name="helpLink">Optional reference for further help.</param>
    [CLSCompliant(true)]
    [method: CLSCompliant(false)]
    public class SyntaxException(ulong errorCode, string message, string? helpLink = null) : UbytecException(errorCode, message, helpLink)
    {
    }
}
