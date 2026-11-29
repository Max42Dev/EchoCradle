using System;
using System.IO;
using System.Text;
using EchoCradle.Orchestration;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace EchoCradle.Rpg
{
    /// <summary>Provenance read from a scene-mesh contract GLB's <c>asset.extras</c>.</summary>
    public sealed class SceneMeshProvenance
    {
        public string PipelineId { get; set; } = "";
        public string Backend { get; set; } = "";
        public string ModelRevision { get; set; } = "";
        public long Seed { get; set; } = -1;
    }

    /// <summary>
    /// Untrusted-output gate for generated scene meshes. Checks the GLB container,
    /// bounded glTF JSON and the orchestrator's mesh contract marker. Placeholder
    /// boxes carry no contract marker, so they can never be shown as generated assets.
    /// </summary>
    public static class SceneMeshValidator
    {
        public const string Contract = "echocradle-scene-mesh/1";
        private const int MaxJsonBytes = 1024 * 1024;

        /// <summary>Full check including the strict transport validator used on download.</summary>
        internal static SceneMeshProvenance ValidateStrict(byte[] glb, uint? expectedSeed)
        {
            try { VisualContainer.Validate(glb, "model/gltf-binary"); }
            catch (OrchestratorException) { throw new InvalidDataException("GLB failed container/resource validation."); }
            return Validate(glb, expectedSeed);
        }

        /// <summary>True when the bytes are a scene-mesh contract GLB (TripoSG/TRELLIS normalised output).</summary>
        public static bool IsSceneContract(byte[] glb)
        {
            try
            {
                Validate(glb, null);
                return true;
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }

        /// <summary>Container + contract check; throws <see cref="InvalidDataException"/>.</summary>
        public static SceneMeshProvenance Validate(byte[] glb, uint? expectedSeed)
        {
            if (glb == null || glb.Length < 28 || glb.Length > SceneAssetStore.MaxGlbBytes)
                throw new InvalidDataException("GLB size out of range.");
            if (U32(glb, 0) != 0x46546c67 || U32(glb, 4) != 2 || U32(glb, 8) != (uint)glb.Length)
                throw new InvalidDataException("Not a complete GLB 2.0 file.");
            uint jsonLength = U32(glb, 12);
            if (U32(glb, 16) != 0x4e4f534a || jsonLength == 0 || jsonLength > MaxJsonBytes || jsonLength > glb.Length - 20)
                throw new InvalidDataException("GLB JSON chunk is missing or out of range.");
            JObject doc;
            try
            {
                string text = new UTF8Encoding(false, true).GetString(glb, 20, (int)jsonLength);
                using (var reader = new JsonTextReader(new StringReader(text)) { MaxDepth = 32, DateParseHandling = DateParseHandling.None })
                    doc = JObject.Load(reader);
            }
            catch (Exception error) when (error is JsonException || error is ArgumentException || error is InvalidCastException)
            {
                throw new InvalidDataException("GLB JSON chunk is not valid JSON.");
            }
            if (!(doc["asset"] is JObject asset) || (string)asset["version"] != "2.0")
                throw new InvalidDataException("GLB is not glTF 2.0.");
            if (!(asset["extras"] is JObject extras) || (string)extras["contract"] != Contract)
                throw new InvalidDataException("GLB is not a scene-mesh contract asset (placeholder or unknown generator).");
            string pipeline = extras["pipeline_id"]?.Type == JTokenType.String ? (string)extras["pipeline_id"] : "";
            if (string.IsNullOrEmpty(pipeline) || pipeline.StartsWith("placeholder", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("GLB provenance does not name a real reconstruction pipeline.");
            if (!(doc["meshes"] is JArray meshes) || meshes.Count == 0)
                throw new InvalidDataException("GLB contains no mesh.");
            long seed = extras["seed"]?.Type == JTokenType.Integer ? (long)extras["seed"] : -1;
            if (expectedSeed.HasValue && seed != expectedSeed.Value)
                throw new InvalidDataException("GLB provenance seed does not match the request.");
            return new SceneMeshProvenance
            {
                PipelineId = Clip(pipeline),
                Backend = extras["backend"]?.Type == JTokenType.String ? Clip((string)extras["backend"]) : "",
                ModelRevision = extras["model_revision"]?.Type == JTokenType.String ? Clip((string)extras["model_revision"]) : "",
                Seed = seed
            };
        }

        private static string Clip(string s) => s.Length > 120 ? s.Substring(0, 120) : s;

        private static uint U32(byte[] b, int at) =>
            (uint)(b[at] | b[at + 1] << 8 | b[at + 2] << 16 | b[at + 3] << 24);
    }
}
