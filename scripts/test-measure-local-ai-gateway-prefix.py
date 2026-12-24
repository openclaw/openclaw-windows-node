"""Offline tests for the measurement boundary; these are not Gateway performance evidence."""
import importlib.util
import io
import json
import pathlib
import unittest
from unittest.mock import patch


path = pathlib.Path(__file__).with_name("measure-local-ai-gateway-prefix.py")
spec = importlib.util.spec_from_file_location("prefix_probe", path)
probe = importlib.util.module_from_spec(spec)
spec.loader.exec_module(probe)


def frame(delta=None, finish=None):
    chunk = {"choices": [{"index": 0, "delta": delta or {}, "finish_reason": finish}]}
    return b"data: " + json.dumps(chunk).encode() + b"\r\n\r\n"


done = b"data: [DONE]\n\n"


class ProbeTests(unittest.TestCase):
    def test_no_echo_fallback_refuses_before_reading_input(self):
        with patch.object(probe.getpass, "getpass", probe.getpass.fallback_getpass), patch("sys.stdin") as stdin:
            with self.assertRaises(probe.getpass.GetPassWarning):
                probe.prompt_token()
            stdin.readline.assert_not_called()

    def test_submitted_to_first_printed_text_not_headers_role_or_reasoning(self):
        clocks = iter([12.5, 13.25])
        displayed = []
        sample = probe.consume(io.BytesIO(
            b": heartbeat\n\n" + frame({"role": "assistant"}) + frame({"reasoning_content": "not visible"})
            + frame({"content": " "}) + frame({"content": "O"}) + frame({"content": "K"}) + frame(finish="stop") + done),
            10, lambda: next(clocks), displayed.append)
        self.assertEqual(["O"], displayed)
        self.assertEqual({"ttft_ms": 2500, "completion_ms": 3250, "normal_stop": True}, sample)

    def test_incomplete_or_unsuccessful_turn_is_not_a_sample(self):
        for stream in [frame({"content": "OK"}), frame({"content": "OK"}) + done,
                       frame(finish="stop") + done, frame({"content": "OK"}, "length") + done,
                       frame({"content": "unexpected"}) + frame(finish="stop") + done,
                       frame({"tool_calls": [{"index": 0}]}) + frame({"content": "OK"}, "stop") + done,
                       frame({"function_call": {"name": "fixture"}}) + frame({"content": "OK"}, "stop") + done,
                       frame({"content": ["OK"]}, "stop") + done, b"data: []\n\n" + done,
                       frame({"content": "O"}) + b'data: {"error": {}}\n\n' + done]:
            with self.subTest(stream=stream), self.assertRaises(ValueError):
                probe.consume(io.BytesIO(stream), 0, lambda: 0, lambda _: None)

    def test_stop_is_terminal_for_choices(self):
        for stream in (
            frame(finish="stop") + frame({"content": "OK"}),
            frame({"content": "O"}, "stop") + frame({"content": "K"}),
            frame({"content": "OK"}, "stop") + frame({"content": " "}),
            frame({"content": "OK"}, "stop") + frame(finish="stop"),
        ):
            with self.subTest(stream=stream), self.assertRaises(ValueError):
                probe.consume(io.BytesIO(stream + done), 0, lambda: 0, lambda _: None)

    def test_usage_only_trailer_after_final_text_and_stop_is_valid(self):
        usage = b'data: {"choices":[],"usage":{"completion_tokens":1}}\n\n'
        sample = probe.consume(io.BytesIO(frame({"content": "OK"}, "stop") + usage + done),
                               0, lambda: 0, lambda _: None)
        self.assertTrue(sample["normal_stop"])


if __name__ == "__main__":
    unittest.main()
