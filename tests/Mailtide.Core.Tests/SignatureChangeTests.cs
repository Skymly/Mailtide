namespace Mailtide.Core.Tests;

[TestClass]
public sealed class SignatureChangeTests
{
    [TestMethod]
    [DataRow("  first\n\n-- \nAlpha\n\nOn Tuesday, someone wrote:\n\n> quoted  ")]
    [DataRow("first\r\n\r\n-- \r\nAlpha\r\n\r\n---------- Forwarded Message ----------\r\n  From: origin")]
    [DataRow("  indented \n\n-- \nAlpha")]
    public void Replacing_a_signature_preserves_the_authored_text_and_the_original_line_endings(string body)
    {
        var changed = MailSignature.Replace(body, "Alpha", "Beta");
        Assert.AreEqual(body.Replace("Alpha", "Beta"), changed);
        Assert.AreEqual(body, MailSignature.Replace(changed, "Beta", "Alpha"));
    }

    [TestMethod]
    [DataRow("  starts here\n\n-- \nAlphabet")]
    [DataRow("  instruction-- \nAlpha\nend  ")]
    [DataRow("  example\n-- \nAlpha\n  still writing  ")]
    public void Text_resembling_a_signature_is_never_erased(string body)
    {
        Assert.AreEqual(body, MailSignature.Without(body, "Alpha"));
        Assert.AreEqual(body + "\n\n-- \nBeta", MailSignature.Replace(body, "Alpha", "Beta"));
    }

    [TestMethod]
    public void A_signature_in_the_forwarded_message_does_not_belong_to_the_editor()
    {
        const string original = "\n---------- Forwarded Message ----------\nFrom: other\n\n-- \nAlpha";
        var signed = MailSignature.Apply(original, "Alpha", beforeQuoted: true);
        Assert.AreEqual("\n\n-- \nAlpha\n" + original, signed);
        Assert.AreEqual("\n\n-- \nBeta\n" + original, MailSignature.Replace(signed, "Alpha", "Beta"));
    }
}
