namespace CVManagement.Abstractions;

/// Thrown when a save changes a row that no longer exists.
public class MissingRowException : Exception
{
    public MissingRowException(string message, Exception inner) : base(message, inner)
    {
    }
}
