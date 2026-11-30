namespace CrmErpDemo.LoadTest;

/// <summary>A failure the tool explains to the user: printed as an error, exit code 1, no stack trace.</summary>
internal sealed class LoadTestException : Exception
{
    /// <summary>Creates the exception.</summary>
    public LoadTestException()
    {
    }

    /// <summary>Creates the exception with a message for the user.</summary>
    public LoadTestException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and its cause.</summary>
    public LoadTestException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
