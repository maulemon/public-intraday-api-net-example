namespace NPS.ID.PublicApi.BinaryApiClient.Connection;

/// <summary>Latest "can login only once" refusal of one connection (R9); cleared by the next accepted <c>connected</c>.</summary>
public sealed class LoginRefusal
{
    public const string Text = "can login only once";

    private long _ticks;

    public DateTime? RefusedAt => Interlocked.Read(ref _ticks) is var t and > 0 ? new DateTime(t, DateTimeKind.Utc) : null;

    /// <summary>Records a refusal when <paramref name="serverText"/> carries the login-once text.</summary>
    public void Refused(string? serverText, DateTime at)
    {
        if (serverText?.Contains(Text, StringComparison.OrdinalIgnoreCase) == true)
            Interlocked.Exchange(ref _ticks, at.Ticks);
    }

    public void Accepted() => Interlocked.Exchange(ref _ticks, 0);
}
