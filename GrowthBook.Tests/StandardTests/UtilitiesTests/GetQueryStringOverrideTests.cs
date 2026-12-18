using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using FluentAssertions;
using GrowthBook.Utilities;
using Xunit;

namespace GrowthBook.Tests.StandardTests.UtilitiesTests;

public class GetQueryStringOverrideTests : UnitTest
{
    [StandardCaseTestCategory("getQueryStringOverride")]
    public class GetQueryStringOverrideTestCase
    {
        [TestPropertyIndex(0)]
        public string TestName { get; set; }
        [TestPropertyIndex(1)]
        public string ExperimentKey { get; set; }
        [TestPropertyIndex(2)]
        public string Url { get; set; }
        [TestPropertyIndex(3)]
        public int NumberOfVariations { get; set; }
        [TestPropertyIndex(4)]
        public int? ExpectedResult { get; set; }
    }

    [Theory]
    [MemberData(nameof(GetMappedTestsInCategory), typeof(GetQueryStringOverrideTestCase))]
    public void GetQueryStringOverride(GetQueryStringOverrideTestCase testCase)
    {
        var actualResult = ExperimentUtilities.GetQueryStringOverride(testCase.ExperimentKey, testCase.Url, testCase.NumberOfVariations);

        actualResult.Should().Be(testCase.ExpectedResult, "because the override should function correctly");
    }

    [Theory]
    [InlineData("not-a-valid-url")]
    [InlineData("http://[invalid?my-exp=1")]
    [InlineData("http://example.com:notaport?my-exp=1")]
    public void GetQueryStringOverride_InvalidUrl_ReturnsNull(string url)
    {
        var actualResult = ExperimentUtilities.GetQueryStringOverride("my-exp", url, 2);

        actualResult.Should().BeNull("because an unparseable URL cannot provide a query string override");
    }
}
