using FluentAssertions;
using GrowthBook.Providers;
using GrowthBook.Tests.StandardTests.GrowthBookTests;
using GrowthBook.Tests.StandardTests.ProviderTests;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GrowthBook.Tests.StandardTests;

/// <summary>
/// Runs the standard cases in the <c>savedGroupReferencesRemote</c> category, which nests its own
/// evalCondition and feature sections.
/// </summary>
public class SavedGroupReferencesRemoteTests : UnitTest
{
    [StandardCaseTestCategory("savedGroupReferencesRemote.evalCondition")]
    public class RemoteGroupEvalConditionTestCase : EvalConditionTests.EvalConditionTestCase { }

    [StandardCaseTestCategory("savedGroupReferencesRemote.feature")]
    public class RemoteGroupFeatureTestCase : FeatureTests.FeatureTestCase { }

    [Theory]
    [MemberData(nameof(GetMappedTestsInCategory), typeof(RemoteGroupEvalConditionTestCase))]
    public void EvalCondition(RemoteGroupEvalConditionTestCase testCase)
    {
        var logger = new NullLogger<ConditionEvaluationProvider>();
        var actualResult = new ConditionEvaluationProvider(logger).EvalCondition(testCase.Attributes, testCase.Condition, testCase.Groups);

        actualResult.Should().Be(testCase.ExpectedValue, "because the condition should evaluate correctly");
    }

    [Theory]
    [MemberData(nameof(GetMappedTestsInCategory), typeof(RemoteGroupFeatureTestCase))]
    public void EvalFeature(RemoteGroupFeatureTestCase testCase)
    {
        var gb = new GrowthBook(testCase.Context);
        var actualResult = gb.EvalFeature(testCase.FeatureName);

        actualResult.Should().BeEquivalentTo(testCase.ExpectedResult, "because every expected property value should have a matching actual property value");
    }
}
