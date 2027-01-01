using Mailtide.Core;

namespace Mailtide.Core.Tests;

[TestClass]
public sealed class SearchPredicateTests
{
    [TestMethod]
    [DataRow("older_than:2147483647y")]
    [DataRow("newer_than:2147483647d")]
    [DataRow("older_than:9000y")]
    [DataRow("on:9999-12-31")]
    public void An_out_of_range_date_token_cannot_throw_or_expose_the_entire_mailbox(string query)
    {
        Assert.AreEqual(query, MessageSearch.Parse(query).Text);
    }

    [TestMethod]
    [DataRow("from:me", false)]
    [DataRow("to:me", true)]
    [DataRow("cc:me", false)]
    [DataRow("bcc:me", true)]
    [DataRow("-to:me", false)]
    [DataRow("-cc:me", true)]
    [DataRow("-bcc:me", false)]
    [DataRow("-from:me", true)]
    [DataRow("-from:help", false)]
    [DataRow("-msgid:<SHARED@host.invalid>", false)]
    [DataRow("-larger:1023", false)]
    [DataRow("-larger:1k", true)]
    [DataRow("-smaller:1025", false)]
    [DataRow("subject:café", true)]
    [DataRow("-subject:café", false)]
    [DataRow("filename:résumé", true)]
    [DataRow("-filename:résumé", false)]
    public void Matching_uses_address_identity_and_individual_fields(string query, bool expected)
    {
        var actual = MessageSearch.Matches(false, true, "CAFE\u0301", "\"anna@example.invalid\" <help@host.invalid>",
            "text", null, query, "joanna@example.invalid", "anna@example.invalid.xyz",
            "\"Name, Anna\" <ANNA@example.invalid>", hasAttachment: true, attachmentNames: ["re\u0301sume\u0301.pdf"],
            internetMessageId: "<shared@host.invalid>", sizeBytes: 1024, selfAddresses: ["anna@example.invalid"]);
        Assert.AreEqual(expected, actual);
    }

    [TestMethod]
    public void Similar_addresses_and_display_names_do_not_define_the_recipient()
    {
        string[] me = ["anna@example.invalid"];
        foreach (var lookalike in new[]
        {
            "joanna@example.invalid", "anna@example.invalid.com", "\"anna@example.invalid\" <other@host.invalid>",
        })
            Assert.IsFalse(MessageSearch.ContainsSelf(lookalike, me), lookalike);

        Assert.IsTrue(MessageSearch.ContainsSelf("One <x@host.invalid>; \"Two, A\" <ANNA@EXAMPLE.INVALID>", me));
    }
}
