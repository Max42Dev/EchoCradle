"""Image input for vision text models: validation, request bounds and token estimates.

Images reach a text model in three ways, all as an ``image`` content part next to
``text`` parts (see :mod:`orchestrator.service_protocol` for the wire form):

1. attached to a message by the caller;
2. the PNG output of an earlier ``image`` job;
3. returned by a tool: a tool result object may carry ``"images": [<image part>...]``.

Inside the orchestrator (TextHost, ``ModelOrchestrator``, Python tools) an image
part carries its bytes: ``{"type": "image", "data": <bytes>}``. The service
resolves its wire references (``artifact_id`` / ``job``) to that form.

Every image is checked here before it reaches llama.cpp (Golden Rule 5: input
from callers and tools is untrusted): PNG or JPEG by magic bytes (the media type
is sniffed, never trusted from a header), bounded bytes, a parseable header with
bounded dimensions; PNGs get the full chunk/CRC/zlib check of
:func:`orchestrator.visual.validate_visual`. Never a URL: images are bytes only,
so nothing is ever fetched. WebP is not accepted: llama.cpp b13007 rejects lossy,
lossless and extended WebP alike ("Failed to load image", exp. 0117).
"""

from __future__ import annotations

import base64
import json
import math
import struct
from dataclasses import dataclass
from typing import Any

#: Media types a caller may send (sniffed from the bytes).
IMAGE_MEDIA_TYPES = ("image/png", "image/jpeg")
#: One image's encoded bytes.
IMAGE_BYTES_LIMIT = 8 * 1024 * 1024
#: Images of one request (message parts and tool results together): an agent that
#: looks at its work after many rounds collects one image per look.
IMAGES_LIMIT = 64
#: Encoded bytes of all images of one request.
IMAGES_BYTES_LIMIT = 64 * 1024 * 1024
#: Pixel bounds (the PNG validator's own bounds).
IMAGE_SIDE_LIMIT = 8192
IMAGE_PIXELS_LIMIT = 16_777_216
#: Tokens added to each image's patch estimate: vision start/end markers plus the
#: projector's minimum size (a 32x32 image costs 11 tokens on Qwen4, exp. 0117).
IMAGE_TOKEN_OVERHEAD = 16


class ImageError(ValueError):
    """An image part or image bytes failed validation."""


@dataclass(frozen=True)
class ImageInput:
    """A validated image: bytes, sniffed media type and pixel size."""

    data: bytes
    media_type: str
    width: int
    height: int

    def data_uri(self) -> str:
        return f"data:{self.media_type};base64,{base64.b64encode(self.data).decode('ascii')}"

    def openai_part(self) -> dict[str, Any]:
        """llama-server's OpenAI-compatible image content part (a data URI, never a URL)."""
        return {"type": "image_url", "image_url": {"url": self.data_uri()}}


def inspect_image(data: Any) -> ImageInput:
    """Validate image bytes; raise :class:`ImageError` with a public reason."""
    if not isinstance(data, (bytes, bytearray, memoryview)):
        raise ImageError("Image data must be bytes.")
    data = bytes(data)
    if not data or len(data) > IMAGE_BYTES_LIMIT:
        raise ImageError("Image exceeds its byte limit.")
    if data.startswith(b"\x89PNG\r\n\x1a\n"):
        from .visual import validate_visual

        try:
            validate_visual(data, "image/png")
        except ValueError as exc:
            raise ImageError("Invalid PNG image.") from exc
        width, height = struct.unpack_from(">II", data, 16)
        media_type = "image/png"
    elif data.startswith(b"\xff\xd8\xff"):
        width, height = _jpeg_size(data)
        media_type = "image/jpeg"
    else:
        raise ImageError("Images must be PNG or JPEG.")
    if (not 1 <= width <= IMAGE_SIDE_LIMIT or not 1 <= height <= IMAGE_SIDE_LIMIT
            or width * height > IMAGE_PIXELS_LIMIT):
        raise ImageError("Image dimensions exceed their limits.")
    return ImageInput(data, media_type, width, height)


#: JPEG start-of-frame markers (baseline, extended, progressive, lossless, ...);
#: C4 (DHT), C8 (JPG) and CC (DAC) share the range but are not frames.
_SOF = frozenset(range(0xC0, 0xD0)) - {0xC4, 0xC8, 0xCC}


def _jpeg_size(data: bytes) -> tuple[int, int]:
    """Width and height from the first frame header; the file must end with EOI."""
    if not data.rstrip(b"\x00").endswith(b"\xff\xd9"):
        raise ImageError("Invalid JPEG image.")
    offset = 2
    while offset + 4 <= len(data):
        if data[offset] != 0xFF:
            raise ImageError("Invalid JPEG image.")
        marker = data[offset + 1]
        if marker == 0xFF:  # Fill byte.
            offset += 1
            continue
        if marker in (0x01, *range(0xD0, 0xD8)):  # Standalone markers.
            offset += 2
            continue
        if marker in (0xD9, 0xDA):  # EOI / start of scan before any frame.
            break
        length = struct.unpack_from(">H", data, offset + 2)[0]
        if length < 2 or offset + 2 + length > len(data):
            raise ImageError("Invalid JPEG image.")
        if marker in _SOF:
            if length < 8:
                raise ImageError("Invalid JPEG image.")
            height, width = struct.unpack_from(">HH", data, offset + 5)
            if not width or not height:
                raise ImageError("Invalid JPEG image.")
            return width, height
        offset += 2 + length
    raise ImageError("Invalid JPEG image.")


def is_image_part(value: Any) -> bool:
    return isinstance(value, dict) and value.get("type") == "image"


def check_images(images: list[ImageInput]) -> None:
    """Request-level bounds: count and total bytes."""
    if len(images) > IMAGES_LIMIT:
        raise ImageError(f"At most {IMAGES_LIMIT} images per request.")
    if sum(len(image.data) for image in images) > IMAGES_BYTES_LIMIT:
        raise ImageError("Images exceed the per-request byte limit.")


def resolved_part(part: Any) -> ImageInput:
    """Validate one in-process image part ``{"type": "image", "data": <bytes>}``."""
    if not isinstance(part, dict) or set(part) != {"type", "data"} or part["type"] != "image":
        raise ImageError("An image part needs exactly type 'image' and data bytes.")
    return inspect_image(part["data"])


def openai_messages(
    messages: list[dict[str, Any]],
) -> tuple[list[dict[str, Any]], list[ImageInput]]:
    """In-process messages -> llama-server messages, plus their validated images.

    String content passes through; a list of ``text``/``image`` parts becomes
    OpenAI parts (images as data URIs). Images are valid in user and tool messages
    (llama-server renders a tool message's images inside the tool response, exp.
    0117). An assistant message of a caller's own agent loop carries its
    ``tool_calls`` as ``{"id", "name", "arguments"}`` (arguments: the model's JSON
    text) and its thinking as ``reasoning``; both become their OpenAI form.
    Request-level bounds (:func:`check_images`) apply to the result.
    """
    converted: list[dict[str, Any]] = []
    images: list[ImageInput] = []
    for message in messages:
        if isinstance(message, dict) and message.get("role") == "assistant" and (
                "tool_calls" in message or "reasoning" in message):
            message = _openai_assistant(message)
        content = message.get("content") if isinstance(message, dict) else None
        if not isinstance(content, list):
            converted.append(message)
            continue
        parts: list[dict[str, Any]] = []
        for part in content:
            if is_image_part(part):
                if message.get("role") not in ("user", "tool"):
                    raise ImageError("Images are only valid in user and tool messages.")
                image = resolved_part(part)
                images.append(image)
                parts.append(image.openai_part())
            elif (isinstance(part, dict) and set(part) == {"type", "text"}
                  and part["type"] == "text" and isinstance(part["text"], str)):
                parts.append({"type": "text", "text": part["text"]})
            else:
                raise ImageError("Content parts must be text or image parts.")
        converted.append({**message, "content": parts})
    check_images(images)
    return converted, images


def _openai_assistant(message: dict[str, Any]) -> dict[str, Any]:
    """An agent-loop assistant message in llama-server's chat form."""
    result: dict[str, Any] = {"role": "assistant", "content": message.get("content") or None}
    if message.get("reasoning"):
        result["reasoning_content"] = message["reasoning"]
    if message.get("tool_calls"):
        result["tool_calls"] = [
            {"id": call["id"], "type": "function",
             "function": {"name": call["name"], "arguments": call["arguments"]}}
            for call in message["tool_calls"]]
    return result


def text_only(content: Any) -> str:
    """Content with every image replaced by a marker (for prompt-size tokenization)."""
    if not isinstance(content, list):
        return content if isinstance(content, str) else ""
    return "".join(part.get("text", "") if part.get("type") == "text" else "<image>"
                   for part in content if isinstance(part, dict))


def tool_images(result: Any) -> list[Any] | None:
    """The ``images`` list of a tool result object, or ``None`` when it has none.

    A tool returns images by putting image parts in a top-level ``images`` list of
    its result object; everything else stays ordinary JSON for the model.
    """
    if not isinstance(result, dict) or "images" not in result:
        return None
    images = result["images"]
    return images if isinstance(images, list) else [images]


def tool_message(call_id: str, result: Any, *, vision: bool,
                 budget: list[int]) -> dict[str, Any]:
    """The tool message for one tool result; returned images become image parts.

    llama-server b13007 accepts image parts inside a ``tool`` message and Qwen4's
    template renders them inside the tool response (exp. 0117). ``budget`` is a
    one-element list holding how many more images this request may carry; it is
    decremented. Images that cannot be shown (a model without vision, an invalid
    image or images list, the request's image limit) are replaced by a note the
    model can read: a tool result never fails the turn.
    """
    parts = tool_images(result)
    if parts is None:
        return {"role": "tool", "tool_call_id": call_id, "content": json.dumps(result)}
    rest = {key: value for key, value in result.items() if key != "images"}
    images: list[ImageInput] = []
    note: str | None = None
    if not parts or not all(map(is_image_part, parts)):
        note = "omitted: images must be a non-empty list of image parts"
    elif not vision:
        note = "omitted: this model cannot see images"
    elif len(parts) > budget[0]:
        note = f"omitted: at most {IMAGES_LIMIT} images per request"
    else:
        try:
            images = [resolved_part(part) for part in parts]
        except ImageError as exc:
            note = f"omitted: {exc}"
    if note is not None:
        return {"role": "tool", "tool_call_id": call_id,
                "content": json.dumps({**rest, "images": note})}
    budget[0] -= len(images)
    labels = [f"image {index + 1} of {len(images)} follows" for index in range(len(images))]
    return {"role": "tool", "tool_call_id": call_id, "content": [
        {"type": "text", "text": json.dumps({**rest, "images": labels})},
        *(image.openai_part() for image in images)]}


def estimate_tokens(image: ImageInput, patch_px: int, max_tokens: int) -> int:
    """Conservative prompt tokens of one image for a projector of ``patch_px`` pixels per
    token side, capped by the server's ``--image-max-tokens``.

    Measured on Qwen4 (32 px, exp. 0117): round(w/32)*round(h/32) + 2 tokens, at least
    11 (256x256: 66, 1024x768: 770, 1920x1080: 2042). Ceil plus
    :data:`IMAGE_TOKEN_OVERHEAD` never underestimates those.
    """
    patches = math.ceil(image.width / patch_px) * math.ceil(image.height / patch_px)
    return min(patches, max_tokens) + IMAGE_TOKEN_OVERHEAD
