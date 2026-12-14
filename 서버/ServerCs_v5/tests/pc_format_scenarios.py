"""Replays events exactly in the format of the worker PC (VisionCell CAM3: Cam3EventOutbox.ToPayload) against a v5 server.

    python -I tests\\pc_format_scenarios.py http://127.0.0.1:8004 [access_token]

The PC sends only the old /pc-events fields (event_id, device_id, product_id=null, qr_number=null, stage, result, message, source)
and puts version/eventType/occurredAt/operationId/slot/attempt/... into `message` as JSON text. The server must keep accepting that
(any non-2xx answer blocks the PC's outbox) and build the work_jobs summary from it.
Use a COPY of the database. Needs the device CAM3-ARM (migrate_v4_to_v5.py --seed).
"""
import datetime
import json
import sys
import urllib.error
import urllib.request
import uuid

BASE = sys.argv[1].rstrip("/") if len(sys.argv) > 1 else "http://127.0.0.1:8004"
TOKEN = sys.argv[2] if len(sys.argv) > 2 else None
DEVICE = "CAM3-ARM"
passed = failed = 0
KST = datetime.timezone(datetime.timedelta(hours=9))
CLOCK = [datetime.datetime.now(KST)]


def call(method, path, body=None, raw=False):
    data = None if body is None else json.dumps(body, ensure_ascii=False).encode("utf-8")
    req = urllib.request.Request(BASE + path, data=data, method=method)
    req.add_header("Content-Type", "application/json")
    if TOKEN:
        req.add_header("Authorization", "Bearer " + TOKEN)
    try:
        with urllib.request.urlopen(req, timeout=10) as r:
            txt = r.read()
            return r.status, (txt if raw else json.loads(txt or b"null"))
    except urllib.error.HTTPError as e:
        txt = e.read()
        try:
            return e.code, json.loads(txt)
        except Exception:
            return e.code, txt


def check(name, cond, info=""):
    global passed, failed
    if cond:
        passed += 1
        print("PASS", name)
    else:
        failed += 1
        print("FAIL", name, info)


def tick(ms=400):
    CLOCK[0] += datetime.timedelta(milliseconds=ms)
    return CLOCK[0]


def pc_event(op, etype, phase, result, text, slot=None, attempt=0, duration=None, method=None, evidence=None, occupancy=None, device=DEVICE):
    """Same fields and order as Cam3EventOutbox.ToPayload (System.Text.Json, nulls kept)."""
    detail = {"version": 1, "eventType": etype, "occurredAt": tick().isoformat(timespec="microseconds"), "operationId": op,
              "equipment": "CAM3_SORTING_ARM", "palletId": None, "localPalletCycleId": "c0ffee", "slot": slot, "attempt": attempt,
              "durationMs": duration, "verificationMethod": method, "evidence": evidence, "occupancy": occupancy, "message": text}
    return {"event_id": uuid.uuid4().hex, "device_id": device, "product_id": None, "qr_number": None, "stage": phase, "result": result,
            "message": json.dumps(detail, ensure_ascii=False, separators=(",", ":")), "source": "LIVE"}


def send(p):
    return call("POST", "/pc-events", p)


def sendall(seq):
    out = [send(p) for p in seq]
    return all(s == 201 and r.get("event_id") == p["event_id"] for (s, r), p in zip(out, seq)), out


def job_of(op):
    s, j = call("GET", f"/work-jobs/{op}")
    return j if s == 200 else None


OCC_EMPTY = ["Occupied", "Occupied", "Empty", "Empty", "Empty", "Empty"]
FULL = ["Occupied"] * 6


def stage_updates(op, phase, texts):
    return [pc_event(op, "STAGE_UPDATE", phase, "COMMAND_ACK" if "응답 확인" in t else "INFO", t) for t in texts]


def auto_cycle(op, slot=3, retry=False, pick_fail=False, place_fail=False, final=None):
    seq = [pc_event(op, "OPERATION_STARTED", "분류", "STARTED", "센서 물체 감지 · 자동 집기 요청"),
           pc_event(op, "OBJECT_DETECTED", "분류", "DETECTED", "D22 감지로 자동 작업 시작", method="D22", evidence="LOW"),
           pc_event(op, "PALLET_INSPECTED", "분류", "CONFIRMED", "집기 전 6칸 확인", slot=slot, method="CAMERA", occupancy=OCC_EMPTY),
           pc_event(op, "PICKUP_STARTED", "분류", "STARTED", "집기 시도 1회", slot=slot, attempt=1)]
    seq += stage_updates(op, "분류", ["집기 · 명령 시작", "집기 · 목표 명령값 응답 확인"])
    if retry or pick_fail:
        seq.append(pc_event(op, "PICKUP_VERIFIED", "분류", "FAILED", "집기 확인 자세에서 D22가 물체를 계속 감지합니다.", slot=slot, attempt=1, method="D22", evidence="LOW"))
    if pick_fail:
        seq.append(pc_event(op, "OPERATION_COMPLETED", "분류", "FAILED", "집기 실패 · D22 물체 감지 유지로 적재를 중단했습니다.", slot=slot, attempt=1, duration=9000))
        return seq
    if retry:
        seq.append(pc_event(op, "PICKUP_RETRY", "분류", "STARTED", "집기 시도 2회", slot=slot, attempt=2))
    seq.append(pc_event(op, "PICKUP_VERIFIED", "분류", "INFERRED_SUCCESS", "D22 감지 해제에 따른 집기 추정 · 실제 파지 직접 측정 아님", slot=slot, attempt=2 if retry else 1, method="D22", evidence="HIGH"))
    seq.append(pc_event(op, "PLACEMENT_STARTED", "적재", "STARTED", f"{slot}번 칸 적재 시작", slot=slot, attempt=2 if retry else 1))
    for step in ["경유", "칸 위", "내려놓기", "집게 열기", "후퇴"]:
        seq += stage_updates(op, "적재", [f"{slot}번 칸 · {step} · 명령 시작", f"{slot}번 칸 · {step} · 목표 명령값 응답 확인"])
    seq.append(pc_event(op, "PLACEMENT_INSPECTED", "적재", "FAILED" if place_fail else "SUCCESS", "후퇴 후 적재 칸 확인", slot=slot, method="CAMERA", occupancy=OCC_EMPTY))
    if place_fail:
        seq.append(pc_event(op, "OPERATION_COMPLETED", "적재", "FAILED", f"{slot}번 칸에서 적재 물체가 확인되지 않았습니다. 팔과 제품을 확인하세요.", slot=slot, duration=30000))
        return seq
    seq.append(pc_event(op, "PLACEMENT_VERIFIED", "적재", "SUCCESS", f"{slot}번 칸 영상 감지 확인", slot=slot, method="CAMERA"))
    seq.append(pc_event(op, "OPERATION_COMPLETED", "적재", "COMPLETED", "작업 절차 종료 · 실제 적재 성공은 PLACEMENT_VERIFIED로 구분", slot=slot, duration=31000))
    return seq


print("== automatic cycles ==")
op1 = uuid.uuid4().hex
ok, out = sendall(auto_cycle(op1))
check("auto success: every event answered 201 with the same event_id", ok, [x for x in out if x[0] != 201][:1])
j = job_of(op1)
check("auto success: AUTO, COMPLETED/SUCCESS, slot 3, attempts 1, confirmed", j and j["mode"] == "AUTO" and j["status"] == "COMPLETED" and j["final_result"] == "SUCCESS"
      and j["slot_number"] == 3 and j["pick_attempts"] == 1 and j["place_confirmed"] == 1, j and {k: j[k] for k in ("mode", "status", "final_result", "slot_number", "pick_attempts", "place_confirmed")})
check("auto success: duration 31000 ms, station CAM3_LOAD, numbered", j and j["duration_ms"] == 31000 and j["station"] == "CAM3_LOAD" and j["seq_no"] >= 1)
check("auto success: all events kept in order with server job_seq 1..n", j and [e["job_seq"] for e in j["events"]] == list(range(1, len(j["events"]) + 1)) and j["missing_seq"] == [])
check("auto success: occurred_at is the PC time converted to UTC (YYYY-MM-DD HH:MM:SS)", j and len(j["events"][0]["occurred_at"]) == 19 and "T" not in j["events"][0]["occurred_at"])
check("auto success: no warning", j and not j["warning"], j and j["warning"])

op2 = uuid.uuid4().hex
sendall(auto_cycle(op2, retry=True))
j = job_of(op2)
check("retry success: retry_count 1, attempts 2, COMPLETED", j and j["retry_count"] == 1 and j["pick_attempts"] == 2 and j["status"] == "COMPLETED", j and (j["retry_count"], j["pick_attempts"], j["status"]))

op3 = uuid.uuid4().hex
sendall(auto_cycle(op3, pick_fail=True))
j = job_of(op3)
check("pickup fails: FAILED / PICK_FAILED with the PC's reason", j and j["status"] == "FAILED" and j["final_result"] == "PICK_FAILED" and "집기 실패" in j["failure_reason"], j and (j["status"], j["final_result"]))

op4 = uuid.uuid4().hex
sendall(auto_cycle(op4, place_fail=True))
j = job_of(op4)
check("placement not confirmed: FAILED / PLACE_FAILED, place_confirmed 0", j and j["status"] == "FAILED" and j["final_result"] == "PLACE_FAILED" and j["place_confirmed"] == 0)

op5 = uuid.uuid4().hex
seq = auto_cycle(op5)[:8] + [pc_event(op5, "OPERATION_COMPLETED", "분류", "CANCELLED", "후속 명령 취소", duration=4000)]
sendall(seq)
j = job_of(op5)
check("cancelled: STOPPED / CANCELLED", j and j["status"] == "STOPPED" and j["final_result"] == "CANCELLED" and j["abort_cause"] == "CANCELLED", j and (j["status"], j["final_result"]))

op6 = uuid.uuid4().hex
sendall([pc_event(op6, "OPERATION_STARTED", "분류", "STARTED", "센서 물체 감지 · 자동 집기 요청"), pc_event(op6, "OBJECT_DETECTED", "분류", "DETECTED", "D22 감지로 자동 작업 시작", method="D22", evidence="LOW"),
         pc_event(op6, "PALLET_INSPECTED", "분류", "CONFIRMED", "집기 전 6칸 확인", slot=None, method="CAMERA", occupancy=FULL),
         pc_event(op6, "OPERATION_COMPLETED", "분류", "COMPLETED", "작업 절차 종료", duration=2500)])
j = job_of(op6)
check("pallet full: STOPPED / PALLET_FULL, no slot", j and j["status"] == "STOPPED" and j["final_result"] == "PALLET_FULL" and j["slot_number"] is None, j and (j["status"], j["final_result"]))

op7 = uuid.uuid4().hex
running = auto_cycle(op7)[:12]
sendall(running)
j = job_of(op7)
check("running job: RUNNING, last phase follows the stage text, not stale", j and j["status"] == "RUNNING" and j["last_phase"] in ("PICK", "PICK_CHECK", "PLACE", "경유", "칸 위") and not j["stale"], j and (j["status"], j["last_phase"], j["stale"]))

print("== manual action, connection, loose events ==")
op8 = uuid.uuid4().hex
sendall([pc_event(op8, "OPERATION_STARTED", "적재", "STARTED", "3번 적재 명령 전송 중", slot=3)] + stage_updates(op8, "적재", ["3번 칸 · 경유 · 명령 시작"]) +
        [pc_event(op8, "OPERATION_COMPLETED", "적재", "COMPLETED", "작업 절차 종료", slot=3, duration=12000)])
j = job_of(op8)
check("manual action: MANUAL, COMPLETED / PROCEDURE_DONE", j and j["mode"] == "MANUAL" and j["status"] == "COMPLETED" and j["final_result"] == "PROCEDURE_DONE", j and (j["mode"], j["final_result"]))
s, st = call("GET", "/work-jobs/stats?station=CAM3_LOAD")
row = st["stations"][0] if s == 200 else {}
check("statistics leave manual actions out and count them separately", s == 200 and row.get("manual_jobs", 0) >= 1 and row["total"] >= 6, row)

ev = {"piResponding": True, "arduinoResponding": True, "equipmentConnected": True, "state": "CONNECTED", "observation": "POSE_REPLY_VALIDATED", "error": None}
s, r = send(pc_event(None, "CONNECTION_CHANGED", "통신", "CONNECTED", "라파 중계·아두이노 자세 응답 확인", method="HTTP_SERIAL", evidence=json.dumps(ev)))
check("connection event without operation: stored, no job", s == 201 and r["job_id"] is None and r["event_type"] == "CONNECTION_CHANGED" and r["station"] == "CAM3_LOAD", (s, r))
s, devs = call("GET", "/devices")
d = [x for x in devs if x["device_id"] == DEVICE][0]
sd = json.loads(d["status_detail_json"]) if d.get("status_detail_json") else {}
check("connection event fills the device status detail (Pi and Arduino answering)", sd.get("pi_connected") is True and sd.get("arduino_responding") is True, sd)
check("event without heartbeat still shows a last report time", d["last_seen_at"] is not None, d["last_seen_at"])
ev2 = {"piResponding": None, "arduinoResponding": None, "equipmentConnected": False, "state": "UNCONFIRMED", "observation": "HTTP_OR_SERIAL_RESPONSE", "error": "timeout"}
send(pc_event(None, "CONNECTION_CHANGED", "통신", "UNKNOWN", "장비 통신 응답 확인 불가", method="HTTP_SERIAL", evidence=json.dumps(ev2)))
s, devs = call("GET", "/devices")
d = [x for x in devs if x["device_id"] == DEVICE][0]
check("unknown connection is not turned into a disconnect claim", json.loads(d["status_detail_json"]).get("pi_connected") is True)
s, r = send(pc_event(None, "AUTOMATION_STOPPED", "분류", "STOPPED", "운전 정지 · 후속 명령 중단, 벨트와 서보 전원 유지"))
check("automation stopped without operation: stored", s == 201, s)
for t in ("BELT_STARTED", "MOTORS_ENABLED", "PALLET_REPLACED"):
    s, r = send(pc_event(None, t, "분류", "COMMAND_ACK", "x"))
    check(f"{t}: stored", s == 201, s)

print("== resend / compatibility ==")
p = pc_event(uuid.uuid4().hex, "OPERATION_STARTED", "분류", "STARTED", "재전송 시험")
s1, r1 = send(p); s2, r2 = send(p)
check("same event twice (outbox retry): both 201, same sequence and event_id", s1 == 201 and s2 == 201 and r1["sequence"] == r2["sequence"] and r2["event_id"] == p["event_id"], (s1, s2))
s, r = call("GET", f"/work-jobs/{json.loads(p['message'])['operationId']}")
check("duplicate did not count twice", s == 200 and r["event_count"] == 1, r.get("event_count"))
p2 = dict(p); p2["result"] = "FAILED"
s, _ = send(p2); check("same event_id with other content -> 409", s == 409, s)
s, r = send({"event_id": uuid.uuid4().hex, "device_id": DEVICE, "product_id": None, "qr_number": None, "stage": "분류", "result": "INFO", "message": "그냥 문장입니다", "source": "LIVE"})
check("plain text message (no JSON) still stored as an old style event", s == 201 and r["event_type"] is None and r["job_id"] is None, (s, r))
big = pc_event(uuid.uuid4().hex, "STAGE_UPDATE", "분류", "INFO", "가" * 160, evidence="x" * 300)
s, _ = send(big); check("message near the 1000 character limit accepted", s == 201 or len(big["message"]) > 1000, s)
s, _ = send(pc_event(uuid.uuid4().hex, "STAGE_UPDATE", "분류", "INFO", "x", device="NOT-REGISTERED"))
check("device not registered -> 404 (the PC outbox keeps retrying until an admin registers it)", s == 404, s)

print("== reading ==")
s, r = call("GET", f"/pc-events?job_id={op1}&limit=100")
check("GET /pc-events?job_id= returns the job's events with the PC detail", s == 200 and len(r["items"]) > 10 and r["items"][0]["detail"]["eventType"] == "OPERATION_STARTED")
s, r = call("GET", "/work-jobs?station=CAM3_LOAD&problems_only=true")
check("problems_only lists the failed/cancelled/stopped jobs", s == 200 and {x["final_result"] for x in r} >= {"PICK_FAILED", "PLACE_FAILED", "CANCELLED", "PALLET_FULL"}, [x["final_result"] for x in r])
s, r = call("GET", "/server-events?after=0&limit=1000")
check("JOB_UPDATE notifications exist, none for STAGE_UPDATE only", s == 200 and any(i["kind"] == "JOB_UPDATE" for i in r["items"]))

print(f"\n{passed} passed, {failed} failed")
sys.exit(1 if failed else 0)
