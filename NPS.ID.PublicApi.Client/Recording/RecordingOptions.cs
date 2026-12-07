namespace NPS.ID.PublicApi.Client.Recording;

public record RecordingOptions
{
    public const string SectionName = "Recording";

    /// <summary>Write every STOMP/SockJS event to NDJSON files. Default true.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Parent folder of the per-run folder <c>yyyyMMdd-HHmmssZ</c>. Relative paths start at the working directory.</summary>
    public string Directory { get; set; } = "recordings";

    /// <summary>Replace the username, other users' ids and free text, company users in the recording. Default true.</summary>
    public bool Redact { get; set; } = true;
}
