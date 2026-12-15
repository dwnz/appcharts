using AppCharts.Model;
using AppCharts.Web.Controllers;
using NUnit.Framework;

namespace AppCharts.Tests;

public class CustomerSortTests
{
    private static CustomerRow Row(long id, string? email, string? user, long mrr) =>
        new(id, Provider.Stripe, $"cus_{id}", email, null, user, new DateTime(2026, 1, (int)id), mrr, mrr * 3, mrr > 0 ? "active" : "lead");

    private static readonly CustomerRow[] Rows =
    [
        Row(1, "bob@example.com", "user 10", 500),
        Row(2, "Alice@example.com", null, 0),
        Row(3, null, "user 9", 900),
        Row(4, "carol@example.com", "user 2", 500)
    ];

    private static long[] Ids(string? sort, bool desc = false) => CustomersController.Sorted(Rows, sort, desc).Select(r => r.Id).ToArray();

    [Test]
    public void With_no_column_the_biggest_customers_come_first() =>
        Assert.That(Ids(null), Is.EqualTo(new long[] { 3, 1, 4, 2 }));

    [Test]
    public void An_unknown_column_keeps_the_usual_order() =>
        Assert.That(Ids("nonsense"), Is.EqualTo(Ids(null)));

    [Test]
    public void Text_ignores_case_and_puts_blanks_last_both_ways()
    {
        // Customer 3 has no email, so it's listed by its store id
        Assert.That(Ids("customer"), Is.EqualTo(new long[] { 2, 1, 4, 3 }));
        Assert.That(Ids("user"), Is.EqualTo(new long[] { 4, 3, 1, 2 }), "user 2, user 9, user 10, then the one with none");
        Assert.That(Ids("user", desc: true), Is.EqualTo(new long[] { 1, 3, 4, 2 }));
    }

    [Test]
    public void Numbers_sort_by_value_and_ties_keep_a_stable_order()
    {
        Assert.That(Ids("mrr"), Is.EqualTo(new long[] { 2, 1, 4, 3 }));
        Assert.That(Ids("MRR", desc: true), Is.EqualTo(new long[] { 3, 1, 4, 2 }));
        Assert.That(Ids("firstSeen", desc: true), Is.EqualTo(new long[] { 4, 3, 2, 1 }));
    }
}
