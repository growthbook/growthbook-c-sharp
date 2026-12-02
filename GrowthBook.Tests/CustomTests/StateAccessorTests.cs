using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace GrowthBook.Tests.CustomTests;

/// <summary>
/// Covers reading back live evaluation state. The point of every accessor here is that the
/// value it hands out cannot be used to change the instance, so the mutation attempts below
/// are the substance of this suite rather than an afterthought.
/// </summary>
public class StateAccessorTests : UnitTest
{
    private static GrowthBook NewInstance(Action<Context> configure = null)
    {
        var context = new Context
        {
            Attributes = JObject.FromObject(new { id = "u1", country = "us" }),
            ForcedVariations = new Dictionary<string, int> { ["exp"] = 1 },
            Url = "https://example.com/pricing"
        };

        configure?.Invoke(context);

        return new GrowthBook(context);
    }

    [Fact]
    public void ItReportsTheAttributes()
    {
        using var growthBook = NewInstance();

        growthBook.GetAttributes()["id"].ToString().Should().Be("u1");
    }

    [Fact]
    public void ChangingTheReturnedAttributesDoesNotChangeTheInstance()
    {
        using var growthBook = NewInstance();

        var attributes = growthBook.GetAttributes();
        attributes["country"] = "ua";
        attributes["added"] = true;

        growthBook.GetAttributes()["country"].ToString().Should().Be("us");
        growthBook.GetAttributes()["added"].Should().BeNull();
    }

    [Fact]
    public void ANestedAttributeIsCopiedToo()
    {
        using var growthBook = NewInstance(context =>
            context.Attributes = JObject.FromObject(new { profile = new { tier = "gold" } }));

        var attributes = growthBook.GetAttributes();
        attributes["profile"]["tier"] = "tampered";

        growthBook.GetAttributes()["profile"]["tier"].ToString().Should().Be("gold");
    }

    [Fact]
    public void ItFollowsAnUpdate()
    {
        using var growthBook = NewInstance();

        growthBook.MergeAttributes(new { plan = "pro" });

        growthBook.GetAttributes()["plan"].ToString().Should().Be("pro");
    }

    [Fact]
    public void AnUnsetAttributeSetIsReportedAsEmptyRatherThanNull()
    {
        using var growthBook = new GrowthBook(new Context { Attributes = null });

        growthBook.GetAttributes().Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public void ItReportsTheForcedVariations()
    {
        using var growthBook = NewInstance();

        growthBook.GetForcedVariations().Should().Contain(new KeyValuePair<string, int>("exp", 1));
    }

    [Fact]
    public void TheForcedVariationsCannotBeWrittenThrough()
    {
        using var growthBook = NewInstance();

        var forcedVariations = (IDictionary<string, int>)growthBook.GetForcedVariations();

        forcedVariations.Invoking(x => x["added"] = 7)
            .Should().Throw<NotSupportedException>("a read-only view fails loudly rather than pretending to accept the write");
    }

    [Fact]
    public void NoForcedVariationsIsReportedAsEmptyRatherThanNull()
    {
        using var growthBook = new GrowthBook(new Context { ForcedVariations = null });

        growthBook.GetForcedVariations().Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public void ItReportsTheUrl()
    {
        using var growthBook = NewInstance();

        growthBook.GetUrl().Should().Be("https://example.com/pricing");
    }

    [Fact]
    public void AnUnsetUrlIsReportedAsEmptyRatherThanNull()
    {
        using var growthBook = NewInstance(context => context.Url = null);

        growthBook.GetUrl().Should().BeEmpty();
    }

    [Fact]
    public void ItReportsTheStickyBucketAssignmentDocs()
    {
        using var growthBook = NewInstance(context => context.StickyBucketAssignmentDocs =
            new Dictionary<string, StickyAssignmentsDocument>
            {
                ["id||u1"] = new StickyAssignmentsDocument
                {
                    AttributeName = "id",
                    AttributeValue = "u1",
                    Assignments = new Dictionary<string, string> { ["exp__0"] = "control" }
                }
            });

        var docs = growthBook.GetStickyBucketAssignmentDocs();

        docs.Should().ContainKey("id||u1");
        docs["id||u1"].Assignments.Should().Contain(new KeyValuePair<string, string>("exp__0", "control"));
    }

    [Fact]
    public void ChangingAReturnedStickyDocumentDoesNotChangeTheInstance()
    {
        using var growthBook = NewInstance(context => context.StickyBucketAssignmentDocs =
            new Dictionary<string, StickyAssignmentsDocument>
            {
                ["id||u1"] = new StickyAssignmentsDocument
                {
                    AttributeName = "id",
                    AttributeValue = "u1",
                    Assignments = new Dictionary<string, string> { ["exp__0"] = "control" }
                }
            });

        var document = growthBook.GetStickyBucketAssignmentDocs()["id||u1"];
        document.AttributeValue = "tampered";
        document.Assignments["exp__0"] = "tampered";

        var reread = growthBook.GetStickyBucketAssignmentDocs()["id||u1"];
        reread.AttributeValue.Should().Be("u1");
        reread.Assignments["exp__0"].Should().Be("control");
    }

    [Fact]
    public void NoStickyBucketingIsReportedAsEmptyRatherThanNull()
    {
        using var growthBook = NewInstance();

        growthBook.GetStickyBucketAssignmentDocs().Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public void TheAccessorsAreReachableThroughTheSeparateInterface()
    {
        using IGrowthBook growthBook = NewInstance();

        growthBook.Should().BeAssignableTo<IGrowthBookStateSource>(
            "a DI-injected consumer only sees IGrowthBook and asks for this with a type check");

        var state = (IGrowthBookStateSource)growthBook;
        state.GetAttributes()["id"].ToString().Should().Be("u1");
        state.GetForcedVariations().Should().ContainKey("exp");
        state.GetUrl().Should().Be("https://example.com/pricing");
        state.GetStickyBucketAssignmentDocs().Should().NotBeNull();
    }

    [Fact]
    public void IGrowthBookItselfIsUnchanged()
    {
        var accessors = typeof(IGrowthBookStateSource).GetMethods().Select(method => method.Name);

        typeof(IGrowthBook).GetMethods().Select(method => method.Name).Should().NotContain(accessors,
            "netstandard2.0 has no default interface members, so a new member would break every implementation of IGrowthBook");
    }
}
