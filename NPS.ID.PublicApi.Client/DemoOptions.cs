namespace NPS.ID.PublicApi.Client;

public record DemoOptions
{
    public const string SectionName = "Demo";

    /// <summary>
    /// When true the worker enters, modifies and sends invalid demo orders. They are real orders on the configured
    /// environment. Default false.
    /// </summary>
    public bool SendOrders { get; set; }
}
