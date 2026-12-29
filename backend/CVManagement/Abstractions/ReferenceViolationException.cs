namespace CVManagement.Abstractions;

/// Thrown when a save refers to a row that no longer exists.
public class ReferenceViolationException : Exception
{
    public ReferenceViolationException(string message, Exception inner) : base(message, inner)
    {
    }
}
