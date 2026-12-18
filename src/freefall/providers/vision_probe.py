"""Desktop provider vision check. Only a generated colour tile leaves the machine."""

import asyncio
import os
import secrets
from io import BytesIO

import httpx
from PIL import Image

from ..config import ConfigError, load_config, split_spec
from ..redact import error_text
from . import get_provider
from .base import Frame, Message, ProviderError


async def probe(spec: str | None = None) -> int:
    colour = secrets.choice(("red", "blue", "yellow", "green"))
    buf = BytesIO()
    Image.new("RGB", (256, 256), colour).save(buf, "JPEG")
    frame = Frame(buf.getvalue(), 256, 256, 0)
    prompt = Message("user", "What colour is this image? Reply with one word: red, blue, yellow or green.")
    try:
        cfg = load_config(app_provider=spec or None)
        vendor, _ = split_spec(cfg.provider)
        if vendor == "fake":
            return 10
        from ..cli import _key_vendor

        required_key = _key_vendor(cfg.provider)
        if required_key is not None and not cfg.api_key(required_key):
            return 12
        provider = get_provider(cfg.provider, cfg)
        if not provider.supports_images:
            return 11
        async with asyncio.timeout(45):
            reply = "".join([part async for part in provider.stream([prompt], images=[frame], max_tokens=512)])
    except ProviderError as exc:
        print(error_text(exc), flush=True)
        return {400: 11, 401: 12, 403: 13, 404: 14, 429: 15}.get(exc.status, 16)
    except (ConfigError, ValueError) as exc:
        print(error_text(exc), flush=True)
        return 10
    except (httpx.HTTPError, TimeoutError):
        return 17
    return 0 if reply.strip().lower().strip(". !*`\"'") == colour else 18


if __name__ == "__main__":
    raise SystemExit(asyncio.run(probe(os.getenv("FREEFALL_PROBE_PROVIDER") or None)))
