"""Run after building ApiSandbox (Debug, .NET 9) on an isolated computer."""
import copy
import json
import socket
import subprocess
import tempfile
import time
import unittest
import uuid
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
from threading import Barrier
from http.client import HTTPConnection
from pathlib import Path


DLL = Path(__file__).resolve().parent / "bin/Debug/net9.0/ApiSandbox.dll"


class AppendTests(unittest.TestCase):
    def request(self, endpoint, body=None, expected=200, method="GET"):
        connection = HTTPConnection("localhost", self.port, timeout=10)
        try:
            path = endpoint if endpoint.startswith("/") else "/api/v1/" + endpoint
            if body is None:
                connection.request(method, path)
            else:
                connection.request("POST" if method == "GET" else method, path, json.dumps(body), {"Content-Type": "application/json"})
            reply = connection.getresponse()
            data = reply.read()
            if isinstance(expected, tuple):
                self.assertIn(reply.status, expected, data[:500])
                return reply.status, json.loads(data)
            self.assertEqual(reply.status, expected, data[:500])
            return json.loads(data) if data else None
        finally:
            connection.close()

    @contextmanager
    def sandbox(self, data, pause=None):
        with socket.socket() as sock:
            sock.bind(("127.0.0.1", 0))
            self.port = sock.getsockname()[1]
        command = ["dotnet", DLL, "--port", str(self.port), "--data", data]
        if pause:
            command += ["--pause-append", pause]
        proc = subprocess.Popen(command, cwd=data, stdout=subprocess.DEVNULL)
        self.process = proc
        try:
            for _ in range(150):
                self.assertIsNone(proc.poll())
                try:
                    info = self.request("")
                    break
                except OSError:
                    time.sleep(0.1)
            else:
                self.fail("sandbox did not start")
            event = data / "events" / info["eventId"]
            self.assertTrue((event / "Event.json").is_file())
            self.assertEqual(info["capabilities"].get("appendReceipts"), info["capabilities"].get("guardedAppend"))
            yield event
        finally:
            if proc.poll() is None:
                proc.terminate()
                proc.wait(timeout=10)

    @staticmethod
    def plan(meeting, number=0):
        seats = [{"pilot": p["id"], "channel": "R" + str(i + 1)}
                 for i, p in enumerate(meeting["pilots"][:8])]
        base = 20001 + 10 * number
        return {"guard": meeting["guard"], "requestId": str(uuid.uuid4()),
                "rounds": [{"externalId": base, "eventType": "TimeTrial", "name": "Sandbox grid",
                            "races": [{"externalId": base + 1, "pilots": seats},
                                      {"externalId": base + 2, "pilots": seats[::-1]}]}]}

    def test_capabilities_and_stale_preview(self):
        with tempfile.TemporaryDirectory() as folder, self.sandbox(Path(folder)) as event:
            for flag in ("appendReceipts", "guardedAppend"):
                self.assertEqual(self.request("")["capabilities"][flag], 1)
            before = self.request("meeting?guard=true")
            body = self.plan(before)
            self.request("meeting/append", dict(body, dryRun=True))
            self.assertFalse((event / "Discarded").exists())
            self.request("event", {"pbLaps": 2}, method="PATCH")
            self.request("meeting/append", body, 409)
            self.request("meeting/append/" + body["requestId"], expected=404)
            self.assertEqual(self.request("meeting")["races"], before["races"])
            (event / "Discarded").write_text("not a directory")
            caps = self.request("")["capabilities"]
            self.assertNotIn("guardedAppend", caps)
            self.assertNotIn("appendReceipts", caps)
            self.request("meeting/append", self.plan(self.request("meeting?guard=true")), 409)

    def test_select_appended_heats(self):
        with tempfile.TemporaryDirectory() as folder, self.sandbox(Path(folder)):
            body = self.plan(self.request("meeting?guard=true"))
            heats = body["rounds"][0]["races"]
            self.assertEqual(len(heats[0]["pilots"]), 8)
            heats[1]["pilots"] = heats[1]["pilots"][:1]
            receipt = self.request("meeting/append", body)
            for heat, saved in zip(heats, receipt["races"], strict=True):
                self.request("race-control/current", {"raceId": saved["id"]}, method="PUT")
                race = self.request("races/current")
                self.assertEqual(race["id"], saved["id"])
                self.assertEqual([(p["pilotId"], p["channel"]["label"]) for p in race["pilots"]],
                                 [(p["pilot"], p["channel"]) for p in heat["pilots"]])

    def test_concurrent_operators(self):
        with tempfile.TemporaryDirectory() as folder, self.sandbox(Path(folder)):
            for index, mode in enumerate(("identical", "key_conflict", "same_draw", "different_draw")):
                with self.subTest(mode=mode):
                    before = self.request("meeting?guard=true")
                    first = self.plan(before, index)
                    second = copy.deepcopy(first)
                    if mode == "key_conflict":
                        second["rounds"][0]["name"] = "Edited grid"
                    elif mode == "same_draw":
                        second["requestId"] = str(uuid.uuid4())
                    elif mode == "different_draw":
                        second = self.plan(before, 10 + index)

                    # Independent clients submit the same guard together.
                    ready = Barrier(2)
                    def submit(body):
                        ready.wait(timeout=10)
                        return self.request("meeting/append", body, expected=(200, 409))
                    with ThreadPoolExecutor(max_workers=2) as pool:
                        replies = list(pool.map(submit, [first, second]))
                    self.assertEqual(sorted(status for status, _ in replies),
                                     [200, 200 if mode == "identical" else 409])
                    if mode == "identical":
                        self.assertEqual(*replies)
                    winner = next(i for i, reply in enumerate(replies) if reply[0] == 200)
                    receipt = replies[winner][1]
                    key = [first, second][winner]["requestId"]
                    self.assertEqual(self.request("meeting/append/" + key)["receipt"], receipt)
                    after = self.request("meeting")
                    self.assertEqual(len(after["rounds"]), len(before["rounds"]) + 1)
                    self.assertEqual(len(after["races"]), len(before["races"]) + 2)
                    self.assertEqual([r["id"] for r in after["races"][-2:]], [r["id"] for r in receipt["races"]])

    def test_deleted_draw_stays_reserved(self):
        with tempfile.TemporaryDirectory() as folder, self.sandbox(Path(folder)):
            body = self.plan(self.request("meeting?guard=true"))
            receipt = self.request("meeting/append", body)
            self.request("rounds/" + receipt["rounds"][0]["id"], method="DELETE")
            current = self.request("meeting?guard=true")
            self.assertNotIn(body["rounds"][0]["externalId"], [r["externalId"] for r in current["rounds"]])
            self.assertEqual(self.request("meeting/append", body), receipt)
            fresh = dict(body, guard=current["guard"], requestId=str(uuid.uuid4()))
            self.request("meeting/append", fresh, 409)
            fresh.pop("requestId")
            self.request("meeting/append", fresh, 400)
            self.assertEqual(self.request("meeting")["races"], current["races"])

    def test_process_kill(self):
        for phase, rounds, races in [("reserved", 0, 0), ("round", 1, 0), ("race", 1, 1),
                                     ("applied", 1, 2), ("complete", 1, 2)]:
            with self.subTest(phase=phase), tempfile.TemporaryDirectory() as folder:
                data = Path(folder)
                # Seed first. The demo initially selects a race, and normal
                # event loading resolves default target laps and rounds timestamps
                # to the JSON database precision. Compare two persisted views.
                with self.sandbox(data):
                    pass
                with self.sandbox(data, pause=phase) as event:
                    before = self.request("meeting?guard=true")
                    original = [event / r["id"] / "Race.json" for r in before["races"] if r["state"] == "finished"]
                    self.assertEqual(len(original), 2)
                    evidence = {path: path.read_bytes() for path in original}
                    body = self.plan(before)
                    key = body["requestId"]
                    with ThreadPoolExecutor(max_workers=1) as pool:
                        pending = pool.submit(self.request, "meeting/append", body)
                        marker = data / "append-paused"
                        for _ in range(400):
                            if marker.exists() and marker.read_text() == phase:
                                break
                            time.sleep(0.02)
                        else:
                            self.fail("did not reach " + phase)
                        self.process.kill()
                        self.process.wait(timeout=10)
                        with self.assertRaises(OSError):
                            pending.result(timeout=10)

                for path, contents in evidence.items():
                    self.assertEqual(path.read_bytes(), contents)
                journal = event / "Discarded" / "Appends" / (key + ".json")
                saved = journal.read_bytes()
                self.assertEqual(json.loads(saved)["request"]["rounds"][0]["races"][0]["pilots"],
                                 body["rounds"][0]["races"][0]["pilots"])
                with self.sandbox(data) as reopened:
                    self.assertEqual(event, reopened)
                    current = self.request("meeting?guard=true")
                    self.assertEqual(len(current["rounds"]), len(before["rounds"]) + rounds)
                    self.assertEqual(len(current["races"]), len(before["races"]) + races)
                    self.assertEqual(current["races"][:len(before["races"])], before["races"])
                    for actual, expected in zip(current["races"][len(before["races"]):], body["rounds"][0]["races"]):
                        self.assertEqual(actual["externalId"], expected["externalId"])
                        self.assertEqual([(p["pilotId"], p["channel"]["label"]) for p in actual["pilots"]],
                                         [(p["pilot"], p["channel"]) for p in expected["pilots"]])
                    status = self.request("meeting/append/" + key)
                    if phase == "complete":
                        self.assertEqual(status["state"], "complete")
                        self.assertEqual(self.request("meeting/append", body), status["receipt"])
                    else:
                        self.assertEqual(status["state"], "uncertain")
                        self.assertIsNone(status["receipt"])
                        self.request("meeting/append", body, 409)
                    self.request("meeting/append", dict(body, requestId=str(uuid.uuid4()), guard=current["guard"]), 409)
                    self.assertEqual(self.request("meeting")["races"], current["races"])
                    self.assertEqual(journal.read_bytes(), saved)

    def test_append(self):
        key = str(uuid.uuid4())
        path = "meeting/append"
        lookup = path + "/" + key
        with tempfile.TemporaryDirectory() as folder:
            data = Path(folder)
            with self.sandbox(data) as event:
                meeting = self.request("meeting?guard=true")
                seats = [{"pilot": p["id"], "channel": "R" + str(i + 1)}
                         for i, p in enumerate(meeting["pilots"][:8])]
                body = {"guard": meeting["guard"], "requestId": key,
                        "rounds": [{"externalId": 9101, "eventType": "TimeTrial", "name": "Practice grid",
                                    "races": [{"externalId": 9201, "pilots": seats}]}]}
                self.assertTrue(self.request(path, dict(body, dryRun=True))["dryRun"])
                self.request(path, dict(body, guard="stale"), 409)
                self.request(path, dict(body, requestId=None), 400)
                self.request(path, dict(body, requestId=str(uuid.UUID(int=0))), 400)
                self.assertEqual(self.request("meeting?guard=true"), meeting)
                self.request(lookup, expected=404)
                receipt = self.request(path, body)
                self.assertEqual(receipt["changed"], 2)
                self.assertEqual(self.request(path, body), receipt)
                self.request(path, dict(body, guard="different"), 409)
                self.request(path, dict(body, rounds=[]), 409)
                self.request(path, dict(body, requestId=str(uuid.uuid4())), 409)
                self.request(f"/events/{event.name}/Discarded/Appends/{key}.json", expected=404)

            with self.sandbox(data) as reopened:
                self.assertEqual(reopened, event)
                status = self.request(lookup)
                self.assertEqual(status, {"state": "complete", "eventId": event.name,
                                          "requestId": key, "receipt": receipt})
                self.assertEqual(self.request(path, body), receipt)
                current = self.request("meeting?guard=true")
                self.assertEqual(len(current["races"]), len(meeting["races"]) + 1)
                self.assertEqual(current["races"][-1]["id"], receipt["races"][0]["id"])

            journal = event / "Discarded" / "Appends" / (key + ".json")
            record = json.loads(journal.read_text())
            damaged = copy.deepcopy(record)
            damaged["request"]["rounds"][0]["races"][0]["pilots"][0]["channel"] = "R8"
            journal.write_text(json.dumps(damaged))
            with self.sandbox(data):
                self.assertNotIn("appendReceipts", self.request("")["capabilities"])
                self.request(lookup, expected=409)
                self.request(path, body, 409)

            # Simulate a lost completion write, leaving the pre-append reservation.
            record["receipt"] = None
            journal.write_text(json.dumps(record))
            with self.sandbox(data):
                self.assertEqual(self.request(lookup)["state"], "uncertain")
                self.request(path, body, 409)
                self.assertEqual(len(self.request("meeting")["races"]), len(current["races"]))

                # A new request key cannot bypass a reservation that was
                # interrupted before its first race was added to the meeting.
                pending = str(uuid.uuid4())
                # First-generation records carried only a fingerprint and IDs.
                reserved = dict(record, requestId=pending, roundIds=[9301], raceIds=[9401])
                reserved.pop("request")
                reserved.pop("version")
                marker = journal.with_name(pending + ".json")
                marker.write_text(json.dumps(reserved))
                guard = self.request("meeting?guard=true")["guard"]
                proposal = {"requestId": str(uuid.uuid4()), "guard": guard, "dryRun": True,
                            "rounds": [{"externalId": 9301, "races": [{"externalId": 9401, "pilots": seats}]}]}
                self.request(path, proposal, 409)
                proposal["rounds"][0]["externalId"] = 9501
                self.request(path, proposal, 409)
                proposal["rounds"][0]["races"][0]["externalId"] = 9601
                self.assertTrue(self.request(path, proposal)["dryRun"])
                marker.write_text("{")
                self.request(path + "/" + pending, expected=409)
                self.request(path, proposal, 409)


if __name__ == "__main__":
    unittest.main()
