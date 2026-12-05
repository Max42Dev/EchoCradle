using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace EchoCradle.Orchestration
{
    /// <summary>
    /// Image input for the agentic model (mirrors <c>orchestrator/images.py</c> and
    /// <c>service_protocol.py</c>). A text message's <c>content</c> is a string or 1..32 parts:
    /// <c>{"type":"text","text":...}</c> and, in user messages only, an image part:
    /// <list type="bullet">
    /// <item><c>{"type":"image","data":byte[]}</c>: PNG/JPEG bytes; the client uploads them
    /// before submitting and releases the upload afterwards.</item>
    /// <item><c>{"type":"image","artifact_id":id}</c>: an artifact from <see cref="OrchestratorClient.UploadImageAsync"/>.</item>
    /// <item><c>{"type":"image","job":id}</c>: the output of an earlier <c>image</c> job.</item>
    /// </list>
    /// A tool handler returns images in a top-level <c>"images"</c> array of its result with the
    /// same part forms; data parts are uploaded and the service consumes them. No URLs.
    /// Only a model whose catalog entry ships a vision projector sees images; check
    /// <see cref="AgenticSeesImages"/> first, otherwise jobs fail with <c>VISION_UNSUPPORTED</c>.
    /// </summary>
    public static class OrchestratorImages
    {
        /// <summary>Bytes of one image.</summary>
        public const int ByteLimit = 8 * 1024 * 1024;
        /// <summary>Images in one request (messages plus tool results).</summary>
        public const int ImagesLimit = 8;
        /// <summary>Pixels on either side of an image.</summary>
        public const int SideLimit = 8192;
        /// <summary>Pixels of an image.</summary>
        public const long PixelsLimit = 16777216;
        internal const int PartsLimit = 32;
        internal const int TextLimit = 16384;
        internal const int MessagesLimit = 64;

        /// <summary>True when the service's agentic text model sees images (<c>kinds.text.vision</c>
        /// of <see cref="OrchestratorClient.CapabilitiesAsync"/>).</summary>
        public static bool AgenticSeesImages(JObject capabilities) =>
            capabilities?["kinds"]?["text"] is JObject text && text["vision"]?.Type == JTokenType.Boolean &&
            (bool)text["vision"];

        /// <summary>An image part carrying PNG/JPEG bytes (uploaded by the client).</summary>
        public static JObject Part(byte[] image) =>
            new JObject { ["type"] = "image", ["data"] = new JValue(image ?? throw new ArgumentNullException(nameof(image))) };

        /// <summary>
        /// Validates PNG or JPEG bytes (magic bytes, container structure, at most
        /// <see cref="ByteLimit"/> bytes, <see cref="SideLimit"/> pixels a side and
        /// <see cref="PixelsLimit"/> pixels) and returns the media type. WebP and anything else
        /// throws <c>INVALID_IMAGE</c> (llama.cpp b13007 cannot decode WebP).
        /// </summary>
        public static string MediaType(byte[] image)
        {
            if (image == null || image.Length == 0 || image.Length > ByteLimit) throw Invalid();
            if (image.Length >= 8 && image[0] == 0x89 && image[1] == 0x50 && image[2] == 0x4E && image[3] == 0x47)
            {
                try { VisualContainer.Validate(image, "image/png"); }
                catch (OrchestratorException) { throw Invalid(); }
                return "image/png";
            }
            if (image.Length >= 4 && image[0] == 0xFF && image[1] == 0xD8 && image[2] == 0xFF)
            {
                JpegSize(image, out int width, out int height);
                if (width > SideLimit || height > SideLimit || (long)width * height > PixelsLimit) throw Invalid();
                return "image/jpeg";
            }
            throw Invalid();
        }

        /// <summary>Validates text messages and their content parts (throws <c>INVALID_TEXT</c>).</summary>
        internal static void ValidateMessages(JArray messages)
        {
            if (messages == null || messages.Count == 0 || messages.Count > MessagesLimit) throw InvalidText();
            int images = 0;
            foreach (JToken item in messages)
            {
                if (!(item is JObject message) || message.Count != 2 || message["role"]?.Type != JTokenType.String)
                    throw InvalidText();
                string role = (string)message["role"];
                if (role != "system" && role != "user" && role != "assistant") throw InvalidText();
                JToken content = message["content"];
                if (content?.Type == JTokenType.String)
                {
                    OrchestratorWire.Text(content, TextLimit);
                    continue;
                }
                if (!(content is JArray parts) || parts.Count == 0 || parts.Count > PartsLimit) throw InvalidText();
                foreach (JToken entry in parts)
                {
                    if (!(entry is JObject part) || part.Count != 2 || part["type"]?.Type != JTokenType.String)
                        throw InvalidText();
                    string type = (string)part["type"];
                    if (type == "text" && part["text"] != null)
                    {
                        OrchestratorWire.Text(part["text"], TextLimit);
                        continue;
                    }
                    if (type != "image" || role != "user") throw InvalidText();
                    ImagePart(part);
                    images++;
                }
            }
            if (images > ImagesLimit) throw InvalidText();
        }

        /// <summary>Validates one image part (any of the three forms).</summary>
        internal static void ImagePart(JObject part)
        {
            if (part.Count != 2 || (string)part["type"] != "image") throw InvalidText();
            if (part["data"] != null)
            {
                if (part["data"].Type != JTokenType.Bytes) throw InvalidText();
                MediaType((byte[])((JValue)part["data"]).Value);
                return;
            }
            JToken id = part["artifact_id"] ?? part["job"];
            if (id?.Type != JTokenType.String || !Guid.TryParse((string)id, out Guid parsed) ||
                (string)id != parsed.ToString("D"))
                throw InvalidText();
        }

        /// <summary>
        /// The data parts under <paramref name="value"/> (messages or a tool result's images),
        /// each to be replaced by an uploaded artifact part.
        /// </summary>
        internal static List<JObject> DataParts(JToken value)
        {
            var found = new List<JObject>();
            if (!(value is JContainer container)) return found;
            foreach (JToken node in container.DescendantsAndSelf())
                if (node is JObject part && part.Count == 2 && (string)part["type"] == "image" &&
                    part["data"]?.Type == JTokenType.Bytes)
                    found.Add(part);
            return found;
        }

        private static void JpegSize(byte[] data, out int width, out int height)
        {
            int end = data.Length;
            while (end > 0 && data[end - 1] == 0) end--;
            if (end < 4 || data[end - 2] != 0xFF || data[end - 1] != 0xD9) throw Invalid();
            int offset = 2;
            while (offset + 4 <= data.Length)
            {
                if (data[offset] != 0xFF) throw Invalid();
                int marker = data[offset + 1];
                if (marker == 0xFF) { offset += 1; continue; } // Fill byte.
                if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7)) { offset += 2; continue; }
                if (marker == 0xD9 || marker == 0xDA) break; // EOI / scan before any frame.
                int length = data[offset + 2] << 8 | data[offset + 3];
                if (length < 2 || offset + 2 + length > data.Length) throw Invalid();
                if (marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC)
                {
                    if (length < 8) throw Invalid();
                    height = data[offset + 5] << 8 | data[offset + 6];
                    width = data[offset + 7] << 8 | data[offset + 8];
                    if (width == 0 || height == 0) throw Invalid();
                    return;
                }
                offset += 2 + length;
            }
            throw Invalid();
        }

        private static OrchestratorException Invalid() => new OrchestratorException("INVALID_IMAGE");
        private static OrchestratorException InvalidText() => new OrchestratorException("INVALID_TEXT");
    }
}
