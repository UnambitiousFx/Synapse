namespace UnambitiousFx.Synapse.Outbox.DynamoDb;

/// <summary>
///     The attributes of a stored entry, besides its keys. They are prefixed because the entries can share a table with
///     the application's own items: an attribute that happens to be the key of one of its indexes would add the entries
///     to that index.
/// </summary>
internal static class OutboxAttributes
{
    public const string Name = "outbox_name";
    public const string Payload = "outbox_payload";
    public const string Headers = "outbox_headers";
    public const string Attempts = "outbox_attempts";
    public const string LastError = "outbox_error";

    /// <summary>The token of the last claim, removed when the entry is released.</summary>
    public const string ClaimToken = "outbox_claim";

    /// <summary>
    ///     When the entry is due, in Unix milliseconds: 0 when it is new, the end of the back-off after a failure, the end
    ///     of the lease while it is claimed.
    /// </summary>
    public const string VisibleAt = "outbox_visible_at";
}
