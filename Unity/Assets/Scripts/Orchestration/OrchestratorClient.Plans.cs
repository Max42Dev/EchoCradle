using System.Net.Http;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace EchoCradle.Orchestration
{
    public sealed partial class OrchestratorClient
    {
        /// <summary>Announces work, or corrects what was announced (<see cref="JobPlan"/>). Returns the id of the plan.</summary>
        internal async Task<string> AnnounceAsync(string planId, JObject plan)
        {
            JObject answer = await JsonAsync(HttpMethod.Post, "/v1/plans" + (planId == null ? "" : "/" + planId), plan, Lifetime, true).ConfigureAwait(false);
            return OrchestratorWire.Id(answer["plan_id"]);
        }
    }
}
