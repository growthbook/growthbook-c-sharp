using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace GrowthBook.Tests.CustomTests;

[CollectionDefinition(nameof(JsonDefaultSettingsCollection), DisableParallelization = true)]
public class JsonDefaultSettingsCollection
{
}

/// <summary>
/// Changes JsonConvert.DefaultSettings for the whole process, so it runs apart from every other test.
/// </summary>
[Collection(nameof(JsonDefaultSettingsCollection))]
public class PayloadExportJsonDefaultsTests
{
    /// <summary>
    /// The export went through the host's default settings, so one that leaves out default values dropped
    /// <c>active: false</c>, and a reader takes an experiment without it for an active one.
    /// </summary>
    [Fact]
    public void TheHostsJsonDefaultsDoNotChangeTheExport()
    {
        var previous = JsonConvert.DefaultSettings;
        JsonConvert.DefaultSettings = () => new JsonSerializerSettings { DefaultValueHandling = DefaultValueHandling.Ignore };

        try
        {
            using var growthBook = new GrowthBook(new Context
            {
                Experiments = new List<Experiment> { new Experiment { Key = "off", Variations = new JArray(0, 1), Active = false } }
            });

            var experiment = (JObject)growthBook.GetPayload()["experiments"][0];
            var active = experiment.Property("active");

            active.Should().NotBeNull("an experiment exported without it reads as active");
            active.Value.Value<bool>().Should().BeFalse();
        }
        finally
        {
            JsonConvert.DefaultSettings = previous;
        }
    }
}
