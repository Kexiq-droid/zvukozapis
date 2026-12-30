"""Deterministic tests for speaker assignment and local fallback."""
import sys
import unittest
from pathlib import Path

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "asr"))
from speakers import Diarizer, Voices, RATE
from worker import Segmenter


class SpeakerTests(unittest.TestCase):
    def test_returning_voice_and_conflicting_names(self):
        a, b, c = np.eye(3, dtype=np.float32)
        speakers = Voices()
        self.assertEqual(speakers.match(a, 2, False, "Здесь будет Иван."), (1, ""))
        self.assertEqual(speakers.match(b, 3, True, "Меня зовут Катя."), (2, "Катя"))
        self.assertEqual(speakers.match(c, 4, True, "Привет, Катя!"), (3, ""))
        self.assertEqual(speakers.match(b, 2, False, "Иван уже здесь."), (2, "Катя"))
        self.assertEqual(speakers.match(a, 3, True, "Я Анна."), (1, "Анна"))
        self.assertEqual(speakers.match(a, 3, False, "Меня зовут Светлана."), (1, ""))
        self.assertEqual(speakers.match(a, 3, False, "Я Анна."), (1, ""))
        self.assertEqual(Voices().match(b, 3, False, "Начнём."), (1, ""))

    def test_short_pause_needs_voice_change(self):
        audio = np.r_[np.ones(2 * RATE), np.zeros(1600), np.ones(2 * RATE)]
        model = Diarizer.__new__(Diarizer)
        model.cuts = lambda samples: []
        a, b = np.eye(2)
        for voices, expected in [([a, b], [32800, len(audio)]), ([a, a], [len(audio)])]:
            model._voice = lambda part: (voices.pop(0), 2)
            self.assertEqual([stop for stop, _, _ in model.turns(audio)], expected)

    def test_fallback_does_not_drop_text(self):
        class NoSpeakerModel:
            def turns(self, samples):
                raise ValueError("simulated failure")

        class ASR:
            def recognize(self, samples):
                return "Проверка."

        events = []
        stream = Segmenter(ASR(), lambda *event: events.append(event), NoSpeakerModel())
        stream.feed(np.sin(np.arange(RATE) * .1).astype(np.float32), final=True)
        self.assertEqual(events, [("plain",), ("segment", 0, 1000, "Проверка.")])


if __name__ == "__main__":
    unittest.main()
