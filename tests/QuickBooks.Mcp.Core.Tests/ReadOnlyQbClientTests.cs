using System.Xml.Linq;
using QuickBooks.Mcp.Core.QbXml;
using QuickBooks.Mcp.Core.Session;

namespace QuickBooks.Mcp.Core.Tests;

public class ReadOnlyQbClientTests
{
    private sealed class RecordingClient : IQbClient
    {
        public List<string> Sent { get; } = [];

        public Task<string> SendAsync(Func<string, string> buildRequest, CancellationToken cancellationToken = default)
        {
            Sent.Add(buildRequest("16.0"));
            return Task.FromResult("<QBXML/>");
        }
    }

    private static Func<string, string> Request(string name) => v => QbXmlRequest.Build(v, name);

    [Theory]
    [InlineData("AccountQueryRq")]
    [InlineData("TransactionQueryRq")]
    [InlineData("GeneralSummaryReportQueryRq")]
    [InlineData("AgingReportQueryRq")]
    [InlineData("TxnDeletedQueryRq")]
    [InlineData("PreferencesQueryRq")]
    [InlineData("DataEventSubscriptionQueryRq")]
    public async Task Queries_and_reports_pass_through(string name)
    {
        var inner = new RecordingClient();

        await new ReadOnlyQbClient(inner).SendAsync(Request(name));

        Assert.Single(inner.Sent);
    }

    [Theory]
    [InlineData("InvoiceAddRq")]
    [InlineData("BillModRq")]
    [InlineData("TxnDelRq")]
    [InlineData("ListDelRq")]
    [InlineData("TxnVoidRq")]
    [InlineData("ListMergeRq")]
    [InlineData("ClearedStatusModRq")]
    [InlineData("DataEventSubscriptionAddRq")]
    [InlineData("TxnDisplayAddRq")]
    public async Task Anything_else_is_refused_before_it_reaches_quickbooks(string name)
    {
        var inner = new RecordingClient();

        var ex = await Assert.ThrowsAsync<ReadOnlyViolationException>(() => new ReadOnlyQbClient(inner).SendAsync(Request(name)));

        Assert.Equal(name, ex.RequestName);
        Assert.Empty(inner.Sent);
    }

    [Fact]
    public void A_write_hidden_after_a_query_in_the_same_envelope_is_refused()
    {
        var doc = XDocument.Parse(QbXmlRequest.Build("16.0", "CustomerQueryRq"));
        doc.Root!.Element("QBXMLMsgsRq")!.Add(new XElement("CustomerAddRq"));

        Assert.Throws<ReadOnlyViolationException>(() => ReadOnlyQbClient.EnsureReadOnly(doc.ToString()));
    }

    [Theory]
    [InlineData("not xml")]
    [InlineData("<QBXML/>")]
    [InlineData("<Other><QBXMLMsgsRq><CustomerQueryRq/></QBXMLMsgsRq></Other>")]
    [InlineData("<QBXML><QBXMLMsgsRq><CustomerQueryRq/></QBXMLMsgsRq><Unknown/></QBXML>")]
    public void Requests_it_cannot_read_are_refused(string xml) =>
        Assert.Throws<ReadOnlyViolationException>(() => ReadOnlyQbClient.EnsureReadOnly(xml));
}
