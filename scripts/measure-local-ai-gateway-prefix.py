"""Measure one fresh-process sample through an isolated, authenticated loopback Gateway.

Example: python scripts/measure-local-ai-gateway-prefix.py --port 18789 --prefix A
Select the Companion-managed provider in that Gateway first. This client never calls
llama-server, restarts processes, enables APIs, or changes the model configuration.
"""

import argparse
import getpass
import http.client
import json
import sys
import time
import warnings


def prompt_token():
    with warnings.catch_warnings():
        warnings.simplefilter("error", getpass.GetPassWarning)
        return getpass.getpass("Isolated Gateway token: ")


def consume(stream, started, now, show):
    """Read Gateway SSE. An HTTP 200, role delta, tool call or [DONE] alone isn't proof."""
    first = None
    reply = ""
    stopped = False
    fields = []
    size = 0
    limit = 1 << 20
    for _ in range(100000):
        line = stream.readline(limit + 1)
        if not line:
            break
        if len(line) > limit:
            raise ValueError("oversize SSE line")
        line = line.rstrip(b"\r\n")
        if line.startswith(b"data:"):
            data = line[5:].removeprefix(b" ")
            size += len(data)
            if size > limit:
                raise ValueError("oversize SSE event")
            fields.append(data)
        if line or not fields:
            continue
        data = b"\n".join(fields)
        fields.clear()
        size = 0
        if data == b"[DONE]":
            if first is None or not stopped or reply.strip() != "OK":
                raise ValueError("stream ended without the requested answer and normal stop")
            return {"ttft_ms": round((first - started) * 1000, 2),
                    "completion_ms": round((now() - started) * 1000, 2), "normal_stop": True}
        payload = json.loads(data)
        if "error" in payload:
            raise ValueError("Gateway reported a stream error")
        for choice in payload.get("choices", []):
            # A usage-only trailer has no choices; no choice may follow a stop.
            if stopped:
                raise ValueError("received a choice after normal stop")
            if choice.get("index", 0) != 0:
                raise ValueError("unexpected additional choice")
            chunk = (choice.get("delta") or {}).get("content") or ""
            reply += chunk
            if len(reply) > 128 or not "OK".startswith(reply.strip()):
                raise ValueError("unexpected answer; sample not accepted")
            if chunk.strip() and first is None:
                show(reply.strip())  # only the known test answer; no prompts or arbitrary model output
                first = now()
            if choice.get("finish_reason") is not None:
                if choice["finish_reason"] != "stop":
                    raise ValueError("run did not stop normally")
                stopped = True
    raise ValueError("incomplete Gateway stream")


def measure(port, variant, secret):
    # No system proxy, redirects, remote hostname, token on argv, or response-body logging.
    conn = http.client.HTTPConnection("127.0.0.1", port, timeout=120)
    headers = {"Authorization": "Bearer " + secret}
    try:
        conn.request("GET", "/v1/models", headers=headers)
        models = conn.getresponse()
        if models.status != 200:
            raise ValueError(f"Gateway model discovery returned HTTP {models.status}")
        targets = json.loads(models.read(1 << 20)).get("data", [])
        if not any(m.get("id") in ("openclaw", "openclaw/default") for m in targets):
            raise ValueError("expected an OpenClaw Gateway, not a model server")
        body = json.dumps({"model": "openclaw", "stream": True, "messages": [
            {"role": "system", "content": "Prefix persistence benchmark variant " + variant + "."},
            {"role": "user", "content": "Reply with exactly OK. Do not use tools."}]})
        started = time.perf_counter()
        conn.request("POST", "/v1/chat/completions", body, headers | {"Content-Type": "application/json"})
        response = conn.getresponse()
        if response.status != 200 or not (response.getheader("Content-Type") or "").startswith("text/event-stream"):
            raise ValueError(f"Gateway did not return an SSE response (HTTP {response.status})")
        return consume(response, started, time.perf_counter,
                       lambda visible: print(visible, file=sys.stderr, flush=True)) | {
                           "prefix_variant": variant, "evidence": "gateway-timing-only", "managed_route_verified": False}
    finally:
        conn.close()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--port", type=int, required=True, help="isolated Gateway HTTP port, NOT the model router port")
    parser.add_argument("--prefix", choices=["A", "B"], required=True)
    args = parser.parse_args()
    if not (0 < args.port <= 65535):
        parser.error("invalid Gateway port")
    try:
        print(json.dumps(measure(args.port, args.prefix, prompt_token())))
    except getpass.GetPassWarning:
        sys.exit("Cannot hide token input. Run this probe in an interactive terminal.")
    except (OSError, ValueError, http.client.HTTPException) as exc:
        # Never print response content, headers or connection credentials.
        print("Invalid sample; check the isolated Gateway, credentials and normal stream completion. Error type:",
              type(exc).__name__, file=sys.stderr)
        sys.exit(1)
