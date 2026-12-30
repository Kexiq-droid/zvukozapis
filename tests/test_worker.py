"""Synthetic speech-worker checks. No devices, model or user recordings."""
import os
import queue
import shutil
import subprocess
import sys
import tempfile
import threading
import unittest
import wave
from pathlib import Path

import numpy as np


ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "asr"))
import worker


def tone(seconds, frequency=400, amplitude=.1, rate=48000):
    t = np.arange(round(seconds * rate)) / rate
    return (np.sin(2 * np.pi * frequency * t) * (32767 * amplitude)).astype("<i2")


def save(path, samples, rate=48000):
    with wave.open(str(path), "wb") as wav:
        wav.setnchannels(1)
        wav.setsampwidth(2)
        wav.setframerate(rate)
        wav.writeframes(samples.tobytes())


class FakeModel:
    def __init__(self):
        self.lengths = []

    def recognize(self, samples):
        assert samples.dtype == np.float32
        assert samples.ndim == 1
        assert np.isfinite(samples).all() and np.abs(samples).max() <= 1
        assert len(samples) <= 18 * worker.RATE
        self.lengths.append(len(samples))
        return "Тест работы."


class WorkerTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.folder = Path(temp.name)
        self.path = self.folder / "Проверка записи.wav"
        self.events = []
        self.model = FakeModel()

    def file_mode(self, samples, rate=48000):
        save(self.path, samples, rate)
        worker.transcribe(self.path, self.model, send=lambda *e: self.events.append(e))
        self.assertEqual(self.events[0], ("ready",))
        self.assertEqual(self.events[-2:], [("progress", 100), ("done",)])
        progress = [value[1] for value in self.events if value[0] == "progress"]
        self.assertEqual(progress, sorted(set(progress)))
        return [e[1:3] for e in self.events if e[0] == "segment"]

    def test_silence(self):
        self.assertEqual(self.file_mode(np.zeros(48000 * 20, "<i2")), [])
        self.assertFalse(self.model.lengths)

    def test_bad_input(self):
        self.path.write_bytes(b"not a wav file")
        with self.assertRaisesRegex(ValueError, "WAV"):
            worker.transcribe(self.path, self.model)
        save(self.path, tone(1), rate=44100)
        with self.assertRaisesRegex(ValueError, "48"):
            worker.transcribe(self.path, self.model)
        self.assertFalse(self.model.lengths)

    def test_quiet_and_tail(self):
        data = np.concatenate((tone(3, 0), tone(1.2, amplitude=.0007),
                               tone(2, 0), tone(.83)))
        stamps = self.file_mode(data)
        self.assertEqual(len(stamps), 2)
        self.assertTrue(2700 <= stamps[0][0] <= 3000)
        self.assertTrue(4200 <= stamps[0][1] <= 4550)
        self.assertTrue(5900 <= stamps[1][0] <= 6200)
        self.assertEqual(stamps[1][1], 7030)

    def test_long_continuous_speech(self):
        stamps = self.file_mode(tone(61.5, rate=16000), 16000)
        self.assertGreaterEqual(len(stamps), 4)
        self.assertEqual(stamps[0][0], 0)
        self.assertEqual(stamps[-1][-1], 61500)
        self.assertTrue(all(a[1] == b[0] for a, b in zip(stamps, stamps[1:])))
        self.assertEqual(sum(self.model.lengths), round(61.5 * worker.RATE))

    def test_resampler(self):
        # Compare streaming with a single conversion, including a 1-sample
        # final block, and verify that out-of-band noise will not alias.
        for hz in [600, 11000]:
            x = np.concatenate((tone(1, hz), np.array([43], "<i2")))
            reference = worker.Resampler(48000).convert(x.tobytes(), True)
            stream = worker.Resampler(48000)
            actual = np.concatenate([stream.convert(x[i:i + 960].tobytes(), i + 960 >= len(x))
                                     for i in range(0, len(x), 960)])
            self.assertEqual(len(actual), 16001)
            np.testing.assert_allclose(actual, reference, atol=1e-6)
            peak = np.max(np.abs(actual[100:-100]))
            self.assertTrue(peak > .095 if hz == 600 else peak < .0005)

    def worker_process(self, live=True):
        save(self.path, np.array([], dtype="<i2") if live else tone(25))
        script = self.folder / "worker.py"
        shutil.copyfile(ROOT / "asr" / "worker.py", script)
        (self.folder / "recognizer.py").write_text(
            'import time\n'
            'class Recognizer:\n'
            '    def recognize(self, x):\n'
            '        time.sleep(.15)\n'
            '        return "Тест\\tидёт.\\n"\n', encoding="utf-8")
        args = [sys.executable, "-I", "-u", str(script), str(self.path)]
        if live:
            args.append("--live")
        proc = subprocess.Popen(args, env=dict(os.environ, MEETING_ASR_STDIN="1"),
                                stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                text=True, encoding="utf-8")

        def cleanup():
            if proc.poll() is None:
                proc.kill()
            proc.wait(timeout=5)
            proc.stdin.close()
            proc.stdout.close()

        self.addCleanup(cleanup)
        lines = queue.Queue()

        def reader():
            for line in proc.stdout:
                lines.put(line.rstrip("\r\n"))

        threading.Thread(target=reader, daemon=True).start()
        # This isolated worker deliberately lacks the speaker models.
        self.assertEqual(lines.get(timeout=10), "plain")
        self.assertEqual(lines.get(timeout=10), "ready")
        return proc, lines

    def test_live_follow_and_finish(self):
        proc, lines = self.worker_process()
        # Mimic the recorder's concurrent writer and stale WAV size field.
        with self.path.open("ab", buffering=0) as wav:
            wav.write(tone(2.1).tobytes())
            self.assertEqual(lines.get(timeout=6), "partial\t0\tТест идёт.")
            wav.write(tone(1, 0).tobytes())
            first = lines.get(timeout=6).split("\t")
            self.assertEqual(first[:2], ["segment", "0"])
            self.assertEqual(first[3], "Тест идёт.")
            wav.write(tone(.37).tobytes())
        proc.stdin.write("finish\n")
        proc.stdin.flush()
        second = lines.get(timeout=6).split("\t")
        self.assertEqual(second[0], "segment")
        self.assertGreaterEqual(int(second[1]), int(first[2]))
        self.assertEqual(second[2:], ["3470", "Тест идёт."])
        self.assertEqual(lines.get(timeout=6), "done")
        self.assertEqual(proc.wait(timeout=6), 0)

    def test_live_cancel(self):
        proc, lines = self.worker_process()
        proc.stdin.close()
        self.assertEqual(proc.wait(timeout=6), 0)
        self.assertTrue(lines.empty())

    def test_file_cancel(self):
        proc, lines = self.worker_process(live=False)
        proc.stdin.close()
        self.assertEqual(proc.wait(timeout=6), 0)
        self.assertNotIn("done", lines.queue)


if __name__ == "__main__":
    unittest.main()
