using System.Xml.Linq;

namespace QuickBooks.Mcp.Core.Session;

/// <summary>Raised when a request that could change the company file is sent while the audit lock is on.</summary>
public sealed class ReadOnlyViolationException(string requestName)
    : InvalidOperationException($"The audit lock only allows read requests; '{requestName}' was refused before reaching QuickBooks.")
{
    /// <summary>The refused request element, e.g. <c>InvoiceAddRq</c>.</summary>
    public string RequestName { get; } = requestName;
}

/// <summary>
/// The audit lock's last line of defence: inspects every built request at the point it is sent and refuses
/// anything that is not a query (<c>*QueryRq</c>, which includes every report request). It does not rely on
/// which tools are registered, so a write that reached the client by any path is stopped here.
/// </summary>
public sealed class ReadOnlyQbClient(IQbClient inner) : IQbClient
{
    private static readonly HashSet<string> Envelopes = new(StringComparer.Ordinal) { "QBXMLMsgsRq", "QBXMLSubscriptionMsgsRq" };

    /// <inheritdoc />
    public Task<string> SendAsync(Func<string, string> buildRequest, CancellationToken cancellationToken = default) =>
        inner.SendAsync(version =>
        {
            var xml = buildRequest(version);
            EnsureReadOnly(xml);
            return xml;
        }, cancellationToken);

    /// <summary>Throws <see cref="ReadOnlyViolationException"/> unless every request in <paramref name="xml"/> is a query.</summary>
    public static void EnsureReadOnly(string xml)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml);
        }
        catch (System.Xml.XmlException)
        {
            throw new ReadOnlyViolationException("(unparseable request)");
        }

        var envelopes = doc.Root?.Elements().Where(e => Envelopes.Contains(e.Name.LocalName)).ToList() ?? [];
        // A request we cannot read is refused: the lock fails closed.
        if (doc.Root?.Name.LocalName != "QBXML" || envelopes.Count == 0 || doc.Root.Elements().Count() != envelopes.Count)
            throw new ReadOnlyViolationException(doc.Root?.Name.LocalName ?? "(empty request)");

        foreach (var request in envelopes.SelectMany(e => e.Elements()))
        {
            if (!request.Name.LocalName.EndsWith("QueryRq", StringComparison.Ordinal))
                throw new ReadOnlyViolationException(request.Name.LocalName);
        }
    }
}
