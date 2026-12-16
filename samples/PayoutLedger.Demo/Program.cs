using PayoutLedger;

const string Merchant = "acme";

var book = new PaymentsBook(new Ledger(), FeeSchedule.Default);

Step("1. Two sales are captured (one webhook arrives twice)");
book.RecordCapture("pay_1", Merchant, 100.00m);
book.RecordCapture("pay_2", Merchant, 250.00m);
book.RecordCapture("pay_1", Merchant, 100.00m); // retry: no second entry
ShowMerchant();

Step("2. Both settle; the available balance is paid out");
book.Settle("pay_1");
book.Settle("pay_2");
var first = book.CreatePayout("po_1", Merchant)!;
book.ConfirmPayout(first.Id);
Console.WriteLine($"   paid out {first.Amount:0.00}");
ShowMerchant();

Step("3. A chargeback on pay_2 arrives after the money left: the balance goes negative");
book.OpenChargeback("cb_1", "pay_2", 250.00m);
ShowMerchant();
Console.WriteLine($"   payout possible? {(book.CreatePayout("po_2", Merchant) is null ? "no, balance below minimum" : "yes")}");

Step("4. A new sale pays the debt back first");
book.RecordCapture("pay_3", Merchant, 400.00m);
book.Settle("pay_3");
ShowMerchant();

Step("5. The merchant wins the dispute: 250.00 comes back, the 15.00 fee does not");
book.WinChargeback("cb_1");
ShowMerchant();

Step("6. A payout bounces and is sent again");
var bounced = book.CreatePayout("po_2", Merchant)!;
book.FailPayout(bounced.Id);
Console.WriteLine($"   po_2 {bounced.Amount:0.00} -> {bounced.Status}");
var resent = book.CreatePayout("po_3", Merchant)!;
book.ConfirmPayout(resent.Id);
Console.WriteLine($"   po_3 {resent.Amount:0.00} -> {resent.Status}");
ShowMerchant();

Step("Journal");
foreach (var entry in book.Entries())
{
    Console.WriteLine($"   #{entry.Sequence,-2} {entry.Description}");
    foreach (var p in entry.Postings)
        Console.WriteLine($"         {(p.Amount > 0 ? "Dr" : "   Cr"),-5} {p.Account.Code,-30} {Math.Abs(p.Amount),10:0.00}");
}

Step("Balances (debits minus credits)");
foreach (var (account, balance) in book.Balances())
    Console.WriteLine($"   {account.Code,-30} {balance,10:0.00}");
Console.WriteLine($"\n   All balances sum to zero: {book.IsInBalance()}");

static void Step(string title) => Console.WriteLine($"\n{title}");

void ShowMerchant() => Console.WriteLine(
    $"   {Merchant}: pending {book.PendingBalance(Merchant):0.00}, available {book.AvailableBalance(Merchant):0.00}");
