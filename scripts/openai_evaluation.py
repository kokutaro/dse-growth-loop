"""OpenAI Chat Completions contract for approved, synthetic evaluation runs."""

from decimal import Decimal
import json
import urllib.request

ENDPOINT = "https://api.openai.com/v1/chat/completions"
MODEL = "gpt-6-luna"
INPUT_BOUND = 16000
OUTPUT_BOUND = 2000
INPUT_PRICE, CACHED_PRICE, OUTPUT_PRICE = map(Decimal, ("0.75", "0.075", "4.50"))
PRICE_SOURCE = "https://developers.openai.com/api/docs/models/gpt-5.4-mini"


def encode(value):
    return json.dumps(
        value, ensure_ascii=False, separators=(",", ":"), allow_nan=False
    ).encode()


def unique(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("Duplicate key in OpenAI response")
        result[key] = value
    return result


def completion(instructions, inputs, name, schema, *, reasoning_effort=None):
    settings = (
        {} if reasoning_effort is None else {"reasoning_effort": reasoning_effort}
    )
    return {
        "model": MODEL,
        "store": False,
        "max_completion_tokens": OUTPUT_BOUND,
        **settings,
        "messages": [
            {"role": "system", "content": instructions},
            {"role": "user", "content": encode(inputs).decode()},
        ],
        "response_format": {
            "type": "json_schema",
            "json_schema": {"name": name, "strict": True, "schema": schema},
        },
    }


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


def sender():
    from env_config import ROOT, load_env

    key = load_env(ROOT / ".env").get("OPENAI_API_KEY", "").strip()
    if not key or not key.isascii() or any(not 33 <= ord(c) <= 126 for c in key):
        raise ValueError("OPENAI_API_KEY is missing or invalid")
    opener = urllib.request.build_opener(NoRedirect)

    def send(payload):
        data = encode(payload)
        if (
            payload.get("model") != MODEL
            or payload.get("store") is not False
            or payload.get("max_completion_tokens") != OUTPUT_BOUND
            or len(data) + 512 > INPUT_BOUND
        ):
            raise ValueError("Invalid OpenAI request or reservation")
        req = urllib.request.Request(
            ENDPOINT,
            data=data,
            headers={
                "Authorization": "Bearer " + key,
                "Content-Type": "application/json",
            },
            method="POST",
        )
        with opener.open(req, timeout=60) as response:
            raw = response.read(128001)
            if len(raw) > 128000:
                raise ValueError("Oversized response")
            return json.loads(raw, object_pairs_hook=unique)

    return send
