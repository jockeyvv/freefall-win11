"""Desktop OpenAI connectivity check. Only a generated colour tile leaves the machine."""

import asyncio
import os
import secrets
from io import BytesIO

import httpx
from PIL import Image

from .base import Frame, Message, ProviderError
from .openai_responses import OpenAIResponses


async def probe(model: str, key: str) -> int:
    if not model.strip() or not key.strip():
        return 10
    colour = secrets.choice(("red", "blue", "yellow", "green"))
    buf = BytesIO()
    Image.new("RGB", (256, 256), colour).save(buf, "JPEG")
    frame = Frame(buf.getvalue(), 256, 256, 0)
    prompt = Message("user", "What colour is this image? Reply with one word: red, blue, yellow or green.")
    provider = OpenAIResponses(model.strip(), api_key=key.strip())
    try:
        async with asyncio.timeout(45):
            reply = "".join([part async for part in provider.stream([prompt], images=[frame], max_tokens=512)])
    except ProviderError as exc:
        return {400: 11, 401: 12, 403: 13, 404: 14, 429: 15}.get(exc.status, 16)
    except (httpx.HTTPError, TimeoutError):
        return 17
    return 0 if reply.strip().lower().rstrip(".") == colour else 18


if __name__ == "__main__":
    raise SystemExit(asyncio.run(probe(os.getenv("FREEFALL_PROBE_MODEL", ""), os.getenv("OPENAI_API_KEY", ""))))
