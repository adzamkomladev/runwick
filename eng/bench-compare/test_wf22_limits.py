import unittest
from wf22_limits import screen, viewer_calls


class Limits(unittest.TestCase):
    def setUp(self):
        self.meta = dict(pairs=5, quick=0, producerCalls=8)
        self.data = dict(pairedRatio=dict(pairs=5, median=1.2))

    def test_requires_full_default_and_all_pairs(self):
        def parked(**kwargs):
            return screen(dict(self.meta, **kwargs), "parked", "p100000", self.data, [])["status"]

        self.assertEqual(parked(), "within limits")
        for options in [dict(quick=1), dict(pairs=7), dict(producerCalls=2)]:
            self.assertEqual(parked(**options), "insufficient evidence")
        self.data["pairedRatio"]["pairs"] = 4
        self.assertEqual(parked(pairs=4), "insufficient evidence")

    def test_both_replay_tails(self):
        self.data["warmP99Ratio"] = dict(pairs=5, median=1.1)
        result = screen(self.meta, "archive", "a10", self.data, [])
        self.assertEqual(result["status"], "miss")
        self.assertTrue(result["checks"]["warm resume p99"]["met"])

    def test_viewers_checks_every_call_and_round(self):
        samples = [(None, dict(viewers=dict(calls={k: dict(p95=250, p99=1000) for k in viewer_calls(3)})))
                   for _ in range(5)]
        self.data["pairedRatio"]["median"] = 0.9
        samples[0][1]["viewers"]["calls"]["nextPage"]["p99"] = 1001
        self.assertEqual(screen(self.meta, "viewers-s3", "viewers", self.data, samples)["status"], "miss")
        self.assertEqual(screen(self.meta, "viewers-s1", "viewers", self.data, samples)["status"], "within limits")


if __name__ == "__main__":
    unittest.main()
