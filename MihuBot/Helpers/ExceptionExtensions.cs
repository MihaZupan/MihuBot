namespace MihuBot.Helpers;

public static class ExceptionExtensions
{
    /// <summary>Formats the exception and all of its inner exceptions as a single line, e.g. for showing in the UI.</summary>
    public static string GetFullMessage(this Exception exception)
    {
        var sb = new StringBuilder();

        for (Exception ex = exception; ex is not null; ex = ex.InnerException)
        {
            if (sb.Length > 0)
            {
                sb.Append(" ---> ");
            }

            sb.Append(ex.GetType().Name).Append(": ").Append(ex.Message);
        }

        return sb.ToString();
    }
}
