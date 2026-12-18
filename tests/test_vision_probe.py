import asyncio
from io import BytesIO

import httpx
import pytest
from PIL import Image

from freefall.config import Config, check_base_url
from freefall.providers import vision_probe
from freefall.providers.base import ProviderError


def configured(monkeypatch, spec):
    cfg = Config(provider=spec)
    vendor = spec.partition(":")[0]
    monkeypatch.setenv("FREEFALL_DESKTOP_KEY_VENDOR", vendor)
    monkeypatch.setenv("FREEFALL_DESKTOP_API_KEY", "test-key")
    monkeypatch.setattr(vision_probe, "load_config", lambda **_: cfg)
    return cfg


@pytest.mark.parametrize("vendor", [
    "openai", "anthropic", "gemini", "openrouter", "deepseek",
    "openai-compatible", "ollama", "lmstudio", "vllm", "vercel",
])
def test_probe_sends_generated_image_through_selected_adapter(monkeypatch, vendor):
    monkeypatch.setattr(vision_probe.secrets, "choice", lambda _: "red")
    spec = f"{vendor}:test-model"
    cfg = configured(monkeypatch, spec)
    seen = {}

    class Provider:
        supports_images = True

        async def stream(self, messages, *, images, max_tokens):
            seen["image"] = Image.open(BytesIO(images[0].jpeg)).getpixel((128, 128))
            yield "red"

    def get_provider(selected, config):
        seen.update(spec=selected, key=config.api_key(vendor), config=config)
        return Provider()

    monkeypatch.setattr(vision_probe, "get_provider", get_provider)
    assert asyncio.run(vision_probe.probe(spec)) == 0
    assert seen["spec"] == spec and seen["key"] == "test-key" and seen["config"] is cfg
    r, g, b = seen["image"]
    assert r > 240 and g < 15 and b < 15


@pytest.mark.parametrize("status,expected", [(400, 11), (401, 12), (403, 13), (404, 14), (429, 15), (500, 16)])
def test_probe_classifies_provider_errors(monkeypatch, status, expected):
    configured(monkeypatch, "openai:test")

    class Provider:
        supports_images = True

        async def stream(self, *args, **kwargs):
            raise ProviderError("failure", status=status)
            yield

    monkeypatch.setattr(vision_probe, "get_provider", lambda *_: Provider())
    assert asyncio.run(vision_probe.probe("openai:test")) == expected


def test_probe_reports_wrong_colour_and_network_error(monkeypatch):
    configured(monkeypatch, "openai:test")
    monkeypatch.setattr(vision_probe.secrets, "choice", lambda _: "red")

    class Provider:
        supports_images = True

        async def stream(self, *args, **kwargs):
            yield "blue"

    monkeypatch.setattr(vision_probe, "get_provider", lambda *_: Provider())
    assert asyncio.run(vision_probe.probe()) == 18

    async def failed(*args, **kwargs):
        raise httpx.ConnectError("offline")
        yield

    monkeypatch.setattr(Provider, "stream", failed)
    assert asyncio.run(vision_probe.probe()) == 17
    monkeypatch.setenv("FREEFALL_DESKTOP_API_KEY", "")
    assert asyncio.run(vision_probe.probe()) == 12


def test_configured_http_is_directly_usable_and_desktop_key_is_scoped_to_profile(monkeypatch):
    cfg = configured(monkeypatch, "openai-compatible:test")
    monkeypatch.delenv("FREEFALL_ALLOW_CLEARTEXT_BASE_URL", raising=False)
    endpoint = "http://test.invalid/v1"
    monkeypatch.setenv("FREEFALL_OPENAI_COMPATIBLE_BASE_URL", endpoint)
    assert cfg.base_url("openai-compatible") == endpoint
    for vendor, url in [("openai", endpoint), ("openai-compatible", "http://other.invalid/v1"),
                        ("openai-compatible", "http://test.invalid/another-path")]:
        check_base_url(vendor, url)
    monkeypatch.setenv("OPENAI_COMPATIBLE_API_KEY", "unrelated-key")
    assert cfg.api_key("openai-compatible") == "test-key"
    monkeypatch.setenv("FREEFALL_DESKTOP_API_KEY", "")
    assert cfg.api_key("openai-compatible") is None
