using System;
using Newtonsoft.Json.Serialization;
using Newtonsoft.Json;
using System.Collections.Generic;
using System.Text;

namespace GrowthBook
{
    [JsonObject(NamingStrategyType = typeof(CamelCaseNamingStrategy))]
    public class UrlPattern
    {
        public string Type { get; set; }
        public bool Include {  get; set; }
        public string Pattern { get; set; }
    }
}
