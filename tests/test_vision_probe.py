import asyncio
from io import BytesIO

import httpx
import pytest
from PIL import Image

from freefall.providers import vision_probe
from freefall.providers.base import ProviderError


def test_probe_sends_generated_image_and_explicit_key(monkeypatch):
    monkeypatch.setattr(vision_probe.secrets, "choice", lambda _: "red")
    seen = {}

    class Provider:
        def __init__(self, model, *, api_key):
            seen.update(model=model, key=api_key)

        async def stream(self, messages, *, images, max_tokens):
            seen["image"] = Image.open(BytesIO(images[0].jpeg)).getpixel((128, 128))
            yield "red"

    monkeypatch.setattr(vision_probe, "OpenAIResponses", Provider)
    assert asyncio.run(vision_probe.probe(" model ", " test-key ")) == 0
    assert seen["model"] == "model" and seen["key"] == "test-key"
    r, g, b = seen["image"]
    assert r > 240 and g < 15 and b < 15


@pytest.mark.parametrize("status,expected", [(400, 11), (401, 12), (403, 13), (404, 14), (429, 15), (500, 16)])
def test_probe_classifies_provider_errors(monkeypatch, status, expected):
    class Provider:
        def __init__(self, *args, **kwargs):
            pass

        async def stream(self, *args, **kwargs):
            raise ProviderError("failure", status=status)
            yield

    monkeypatch.setattr(vision_probe, "OpenAIResponses", Provider)
    assert asyncio.run(vision_probe.probe("model", "key")) == expected


def test_probe_reports_wrong_colour_and_network_error(monkeypatch):
    monkeypatch.setattr(vision_probe.secrets, "choice", lambda _: "red")

    class Provider:
        def __init__(self, *args, **kwargs):
            pass

        async def stream(self, *args, **kwargs):
            yield "blue"

    monkeypatch.setattr(vision_probe, "OpenAIResponses", Provider)
    assert asyncio.run(vision_probe.probe("model", "key")) == 18

    async def failed(*args, **kwargs):
        raise httpx.ConnectError("offline")
        yield

    monkeypatch.setattr(Provider, "stream", failed)
    assert asyncio.run(vision_probe.probe("model", "key")) == 17
    assert asyncio.run(vision_probe.probe("", "key")) == 10
