using Ziarno.Verification;

if (args is ["--measure"])
{
    CheckSet.Run();
    return;
}

// What the application gave the model: two documents and the result of a tool.
string[] sources =
[
    "Invoice FV/310/2026 of 4 December 2026. Payment is due within 14 days of delivery. Total: EUR 1,230.00.",
    "Contract, section 7. Either party may terminate this contract with three months' notice, given in writing.",
    """{"openInvoices": 3, "balance": -1230.00, "change": -0.184}""",
];

// The same question answered five times. Only the first answer agrees with the sources.
string[] answers =
[
    "You have two weeks to pay EUR 1,230 [1]. The contract can be terminated with 3 months' notice [2].",
    "You have 7 days to pay EUR 1,230 [1].",
    "Payment is due within 14 days [1], and the contract can be terminated with 7 months' notice [2].",
    "The invoice of 12 April 2026 is for EUR 1,320 [1].",
    "The contract says \"either party may terminate this contract at any time\" [2].",
];

foreach (var answer in answers)
{
    var check = AnswerVerifier.Verify(answer, sources);
    Console.WriteLine(answer);
    Console.WriteLine($"  {check.Describe()}");
}
