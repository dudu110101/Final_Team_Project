"""Replays the CAM1 supply / CAM3 loading work-log scenarios against a v5 server and checks the results.

    python -I tests\\work_log_scenarios.py http://127.0.0.1:8004 [access_token]

Use a COPY of the database (or a server started with GEAR_DB_PATH pointing to a scratch copy): the test writes rows.
Every job/event ID contains a run tag, so the test can run again on the same database.
Needs the devices CAM1-SUPPLY and CAM3-ARM and the pallet PALLET-1 (migrate_v4_to_v5.py --seed).
"""
import datetime
import json
import sys
import urllib.error
import urllib.request

BASE = sys.argv[1].rstrip("/") if len(sys.argv) > 1 else "http://127.0.0.1:8004"
TOKEN = sys.argv[2] if len(sys.argv) > 2 else None
TAG = datetime.datetime.now(datetime.timezone.utc).replace(tzinfo=None).strftime("%H%M%S")
passed = failed = 0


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


def ts(offset=0):
    return (datetime.datetime.now(datetime.timezone.utc).replace(tzinfo=None) + datetime.timedelta(seconds=offset)).strftime("%Y-%m-%d %H:%M:%S")


_n = [0]


def ev(job, seq, etype, result, msg, detail, device="CAM3-ARM", offset=None, **extra):
    _n[0] += 1
    b = {"event_id": f"E{TAG}-{_n[0]:04d}", "device_id": device, "job_id": job, "job_seq": seq, "event_type": etype,
         "result": result, "message": msg, "occurred_at": ts(seq if offset is None else offset), "source": "TEST", "detail": detail}
    b.update(extra)
    return b


def post(b):
    return call("POST", "/pc-events", b)


def job(job_id):
    s, j = call("GET", f"/work-jobs/{job_id}")
    return j if s == 200 else None


# ---------- CAM3 ----------
def cam3_full(job_id, no, slot, retry=False, final="SUCCESS", place="SUCCESS"):
    seq = 0
    def nxt():
        nonlocal seq
        seq += 1
        return seq
    out = []
    out.append(post(ev(job_id, nxt(), "OBJECT_DETECTED", "DETECTED", "D22 물체 감지", {"detected_at": ts(), "job_no": no})))
    out.append(post(ev(job_id, nxt(), "PALLET_CHECKED", "OK", "1~6번 칸 확인", {"slot_states": ["OCCUPIED"] * (slot - 1) + ["EMPTY"] * (7 - slot), "target_slot": slot, "pallet_id": "PALLET-1"})))
    out.append(post(ev(job_id, nxt(), "PICK_STARTED", "STARTED", "집기 시작", {"started_at": ts(), "attempt_no": 1})))
    if retry:
        out.append(post(ev(job_id, nxt(), "PICK_VERIFIED", "FAILED", "D22 감지 유지", {"d22_state": "DETECTED", "attempt_no": 1})))
        out.append(post(ev(job_id, nxt(), "PICK_RETRY", "RETRY", "재시도 1/1", {"retry_count": 1, "reason": "D22_STILL_DETECTED"})))
        out.append(post(ev(job_id, nxt(), "PICK_STARTED", "STARTED", "집기 시작", {"started_at": ts(), "attempt_no": 2})))
    if final == "PICK_FAILED":
        out.append(post(ev(job_id, nxt(), "PICK_VERIFIED", "FAILED", "D22 감지 유지", {"d22_state": "DETECTED", "attempt_no": 2 if retry else 1})))
        out.append(post(ev(job_id, nxt(), "JOB_FINISHED", "PICK_FAILED", "집기 실패", {"final_result": "PICK_FAILED", "duration_ms": 9000})))
        return out
    out.append(post(ev(job_id, nxt(), "PICK_VERIFIED", "SUCCESS", "D22 해제 확인", {"d22_state": "CLEAR", "attempt_no": 2 if retry else 1})))
    out.append(post(ev(job_id, nxt(), "PLACE_STARTED", "STARTED", f"{slot}번 칸 적재 시작", {"pallet_id": "PALLET-1", "slot_number": slot})))
    for ph in ["VIA", "ABOVE_SLOT", "LOWERING", "GRIPPER_OPEN", "RETREAT"]:
        out.append(post(ev(job_id, nxt(), "PLACE_PHASE", ph, "단계 변경", {"phase": ph})))
    out.append(post(ev(job_id, nxt(), "PLACE_VERIFIED", place, "적재 확인", {"camera_result": place, "slot_number": slot})))
    out.append(post(ev(job_id, nxt(), "JOB_FINISHED", final, "작업 종료", {"final_result": final, "duration_ms": 31000})))
    return out


print("== CAM3 scenarios ==")
j1 = f"J-{TAG}-0001"
r = cam3_full(j1, 1, 3)
check("cam3 one-shot: all events stored (201)", all(s == 201 for s, _ in r), [x for x in r if x[0] != 201][:1])
d = job(j1)
check("cam3 one-shot: COMPLETED, slot 3, pallet, attempts 1, confirmed", d and d["status"] == "COMPLETED" and d["slot_number"] == 3
      and d["pallet_id"] == "PALLET-1" and d["pick_attempts"] == 1 and d["place_confirmed"] == 1 and d["final_result"] == "SUCCESS", d and {k: d[k] for k in ("status", "slot_number", "pick_attempts", "place_confirmed")})
check("cam3 one-shot: duration 31000 and event_count 12", d and d["duration_ms"] == 31000 and d["event_count"] == 12, d and (d["duration_ms"], d["event_count"]))
check("cam3 one-shot: last_phase PLACE_CHECK", d and d["last_phase"] == "PLACE_CHECK")

j2 = f"J-{TAG}-0002"
cam3_full(j2, 2, 4, retry=True)
d = job(j2)
check("cam3 retry success: retry_count 1, attempts 2, COMPLETED", d and d["retry_count"] == 1 and d["pick_attempts"] == 2 and d["status"] == "COMPLETED", d and {k: d[k] for k in ("retry_count", "pick_attempts", "status")})

j3 = f"J-{TAG}-0003"
cam3_full(j3, 3, 4, retry=True, final="PICK_FAILED")
d = job(j3)
check("cam3 retry fails: FAILED / PICK_FAILED with reason", d and d["status"] == "FAILED" and d["final_result"] == "PICK_FAILED" and d["failure_reason"], d and d["status"])

j4 = f"J-{TAG}-0004"
cam3_full(j4, 4, 5, final="PLACE_FAILED", place="FAILED")
d = job(j4)
check("cam3 place not confirmed: FAILED / PLACE_FAILED, place_confirmed 0", d and d["status"] == "FAILED" and d["final_result"] == "PLACE_FAILED" and d["place_confirmed"] == 0)

j5 = f"J-{TAG}-0005"
post(ev(j5, 1, "OBJECT_DETECTED", "DETECTED", "D22 물체 감지", {"detected_at": ts(), "job_no": 5}))
post(ev(j5, 2, "PLACE_PHASE", "VIA", "단계 변경", {"phase": "VIA"}))
s, _ = post(ev(j5, 3, "JOB_STOPPED", "STOPPED", "통신 끊김으로 정지", {"phase": "PLACE_VIA", "cause": "CONNECTION_LOST"}))
d = job(j5)
check("cam3 connection lost: STOPPED with cause", s == 201 and d and d["status"] == "STOPPED" and d["abort_cause"] == "CONNECTION_LOST" and d["last_phase"] == "PLACE_VIA", d and (d["status"], d["abort_cause"]))

s, e = call("POST", "/errors", {"error_id": f"ERR-{TAG}-1", "device_id": "CAM3-ARM", "error_code": "ESTOP", "severity": "CRITICAL", "description": "긴급 정지", "occurred_at": ts(-5)})
check("error with occurred_at stored", s == 201 and e["occurred_at"] == ts(-5)[:17] + e["occurred_at"][17:], (s, e))
j6 = f"J-{TAG}-0006"
post(ev(j6, 1, "OBJECT_DETECTED", "DETECTED", "D22 물체 감지", {"detected_at": ts(), "job_no": 6}))
s, _ = post(ev(j6, 2, "JOB_ERROR", "ERROR", "긴급 정지", {"phase": "PICK", "cause": "EMERGENCY_STOP", "error_id": f"ERR-{TAG}-1"}))
d = job(j6)
check("cam3 emergency stop: ERROR linked to error_id", s == 201 and d and d["status"] == "ERROR" and d["error_id"] == f"ERR-{TAG}-1", d and (d["status"], d["error_id"], d["warning"]))

j7 = f"J-{TAG}-0007"
post(ev(j7, 1, "OBJECT_DETECTED", "DETECTED", "D22 물체 감지", {"detected_at": ts(), "job_no": 7}))
s, _ = post(ev(j7, 2, "PALLET_CHECKED", "FULL", "팔레트 가득 참", {"slot_states": ["OCCUPIED"] * 6}))
s2, _ = post(ev(j7, 3, "JOB_STOPPED", "STOPPED", "팔레트 가득 참 · 자동 집기 종료", {"phase": "PALLET_CHECK", "cause": "PALLET_FULL"}))
d = job(j7)
check("cam3 pallet full: FULL accepted without target slot, job STOPPED", s == 201 and s2 == 201 and d and d["status"] == "STOPPED" and d["slot_number"] is None)

# ---------- CAM1 ----------
print("== CAM1 scenarios ==")
sess = f"5e9c{TAG}-aaaa-bbbb-cccc-0123456789ab"
g1 = f"{sess}-G001"
s, row = call("POST", "/pc-events", {"event_id": g1, "device_id": "CAM1-SUPPLY", "job_id": g1, "job_seq": 1, "event_type": "SUPPLY_GEAR_DONE", "result": "COMPLETED",
                                      "message": "기어 공급 완료", "occurred_at": ts(), "source": "TEST",
                                      "detail": {"session_id": sess, "gear_no": 1, "mode": "CONTINUOUS", "started_at": ts(-45), "cylinder_started_at": ts(-8), "ended_at": ts(), "outcome": "COMPLETED", "gear_x": 320, "gear_y": 240}})
d = job(g1)
check("cam1 gear completed: stored, COMPLETED, ~45 s", s == 201 and d and d["status"] == "COMPLETED" and d["station"] == "CAM1_SUPPLY" and d["mode"] == "CONTINUOUS" and 44000 <= d["duration_ms"] <= 46000, (s, d and (d["status"], d["duration_ms"])))
check("cam1 gear: stage defaults to 공급, session and gear number kept", row.get("stage") == "공급" and d["session_id"] == sess and d["seq_no"] == 1)
g2 = f"{sess}-G002"
body = {"event_id": g2, "device_id": "CAM1-SUPPLY", "job_id": g2, "event_type": "SUPPLY_GEAR_DONE", "result": "ABORTED", "message": "실린더 응답이 없습니다",
        "occurred_at": ts(), "source": "TEST", "detail": {"session_id": sess, "gear_no": 2, "mode": "SINGLE", "started_at": ts(-60), "ended_at": ts(), "outcome": "ABORTED", "abort_cause": "TIMEOUT"}}
s, _ = post(body)
d = job(g2)
check("cam1 gear aborted: STOPPED, cause TIMEOUT, reason kept", s == 201 and d and d["status"] == "STOPPED" and d["abort_cause"] == "TIMEOUT" and d["failure_reason"] == "실린더 응답이 없습니다")
b2 = json.loads(json.dumps(body))
b2["event_id"] = f"{sess}-G003"; b2["job_id"] = f"{sess}-G003"; del b2["detail"]["abort_cause"]
s, _ = post(b2)
check("cam1 aborted without abort_cause -> 422", s == 422, s)
s, _ = post({"event_id": f"E{TAG}-S1", "device_id": "CAM1-SUPPLY", "event_type": "SUPPLY_SESSION_STARTED", "result": "STARTED", "message": "운전 시작", "occurred_at": ts(), "source": "TEST",
             "detail": {"session_id": sess, "teaching_file": "최종.json"}})
check("cam1 session started (no job needed)", s == 201, s)
s, _ = post({"event_id": f"E{TAG}-S2", "device_id": "CAM1-SUPPLY", "event_type": "SUPPLY_SESSION_STARTED", "result": "STARTED", "message": "운전 시작", "occurred_at": ts(), "source": "TEST",
             "detail": {"session_id": sess, "teaching_file": "C:\\teach\\최종.json"}})
check("cam1 teaching file with a folder path -> 422", s == 422, s)
s, _ = post({"event_id": f"E{TAG}-S3", "device_id": "CAM1-SUPPLY", "event_type": "SUPPLY_OPERATOR_ACTION", "result": "OK", "message": "초기 자세", "occurred_at": ts(), "source": "TEST", "detail": {"action": "HOME_POSE"}})
check("cam1 operator action", s == 201, s)

# ---------- robustness ----------
print("== robustness ==")
b = ev(f"J-{TAG}-0009", 1, "OBJECT_DETECTED", "DETECTED", "중복 시험", {"detected_at": ts(), "job_no": 9})
s1, r1 = post(b); s2, r2 = post(b)
check("same event twice: both 201, same sequence, one row", s1 == 201 and s2 == 201 and r1["sequence"] == r2["sequence"])
b3 = dict(b); b3["message"] = "다른 내용"
s, _ = post(b3)
check("same event_id, other content -> 409", s == 409, s)
b4 = ev(f"J-{TAG}-0010", 1, "OBJECT_DETECTED", "DETECTED", "x", {"detected_at": ts(), "job_no": 10}); b4["unknown_field"] = 1
s, _ = post(b4); check("unknown field -> 422", s == 422, s)
b5 = ev(f"J-{TAG}-0010", 1, "OBJECT_DETECTED", "DETECTED", "x", {"detected_at": ts(), "job_no": 10}, occurred_at="2026-11-24T01:08:53Z")
s, _ = post(b5); check("ISO time (T/Z) -> 422", s == 422, s)
b6 = ev(f"J-{TAG}-0010", 1, "NOPE", "DETECTED", "x", {})
s, _ = post(b6); check("unknown event_type -> 422", s == 422, s)
b7 = ev(f"J-{TAG}-0010", 1, "PLACE_STARTED", "STARTED", "x", {"pallet_id": "PALLET-1", "slot_number": 9})
s, _ = post(b7); check("slot_number 9 -> 422", s == 422, s)
b8 = ev(f"J-{TAG}-0010", 1, "OBJECT_DETECTED", "DETECTED", "x", {"detected_at": ts(), "job_no": 10}, device="NO-SUCH-DEVICE")
s, _ = post(b8); check("unknown device -> 404", s == 404, s)
s, _ = post({"event_id": f"E{TAG}-L1", "device_id": "CAM3-ARM", "stage": "QR 인식", "result": "OK", "message": "QR 1번 인식", "source": "TEST"})
check("old v2 event still accepted", s == 201, s)
s, _ = post({"event_id": f"E{TAG}-L2", "device_id": "CAM3-ARM", "stage": "QR 인식", "result": "OK", "message": "x", "source": "TEST", "job_id": "J1"})
check("job_id without event_type -> 422", s == 422, s)
s, _ = post(ev(f"J-{TAG}-0011", 1, "OBJECT_DETECTED", "DETECTED", "x", {"detected_at": ts(), "job_no": 11}, station="CAM1_SUPPLY"))
check("station not matching event_type -> 422", s == 422, s)

# out of order + job_seq gap + warning
jo = f"J-{TAG}-0012"
post(ev(jo, 1, "OBJECT_DETECTED", "DETECTED", "x", {"detected_at": ts(), "job_no": 12}))
post(ev(jo, 4, "JOB_FINISHED", "SUCCESS", "x", {"final_result": "SUCCESS", "duration_ms": 1000}))
post(ev(jo, 3, "PLACE_VERIFIED", "SUCCESS", "late", {"camera_result": "SUCCESS", "slot_number": 2}))
d = job(jo)
check("out-of-order event stored, kept as warning, job stays COMPLETED", d and d["status"] == "COMPLETED" and d["warning"] and "순서" in d["warning"] and d["event_count"] == 3, d and (d["status"], d["warning"]))
check("missing sequence numbers reported (2)", d and d["missing_seq"] == [2], d and d["missing_seq"])
jf = f"J-{TAG}-0013"
post(ev(jf, 1, "OBJECT_DETECTED", "DETECTED", "x", {"detected_at": ts(-3 * 86400), "job_no": 13}, offset=-3 * 86400))
d = job(jf)
check("PC clock 3 days off: stored, warning set", d and d["warning"] and "시계" in d["warning"], d and d["warning"])

# batch
bb = [ev(f"J-{TAG}-0014", 1, "OBJECT_DETECTED", "DETECTED", "batch1", {"detected_at": ts(), "job_no": 14}),
      b,   # duplicate
      ev(f"J-{TAG}-0014", 2, "PICK_STARTED", "STARTED", "bad", {"attempt_no": 0}),   # invalid
      ev(f"J-{TAG}-0014", 3, "PICK_STARTED", "STARTED", "batch3", {"attempt_no": 1})]
s, r = call("POST", "/pc-events/batch", {"events": bb})
check("batch: 2 stored, 1 duplicate, 1 failed, others not blocked", s == 200 and (r["stored"], r["duplicate"], r["failed"]) == (2, 1, 1) and r["results"][2]["http_status"] == 422, (s, r.get("stored"), r.get("duplicate"), r.get("failed")))
s, r = call("POST", "/pc-events/batch", {"events": []}); check("batch empty -> 422", s == 422, s)

# listing
s, r = call("GET", f"/pc-events?job_id={j1}&limit=100")
check("GET /pc-events?job_id= returns the 12 events in order with parsed detail", s == 200 and len(r["items"]) == 12 and r["items"][0]["detail"]["job_no"] == 1)
s, r = call("GET", "/pc-events?station=CAM1_SUPPLY&event_type=SUPPLY_GEAR_DONE")
check("GET /pc-events filter station+event_type", s == 200 and len(r["items"]) >= 2 and all(i["station"] == "CAM1_SUPPLY" for i in r["items"]))
s, r = call("GET", "/work-jobs?station=CAM3_LOAD&problems_only=true")
check("GET /work-jobs problems_only", s == 200 and len(r) >= 4 and all(x["status"] in ("FAILED", "STOPPED", "ERROR") for x in r))
s, r = call("GET", "/work-jobs/stats")
st = {x["station"]: x for x in r["stations"]} if s == 200 else {}
check("GET /work-jobs/stats per station", s == 200 and st["CAM3_LOAD"]["completed"] >= 2 and st["CAM1_SUPPLY"]["completed"] >= 1 and st["CAM3_LOAD"]["retry_jobs"] >= 2, st)
s, r = call("GET", "/work-jobs/NOPE-1"); check("GET /work-jobs/unknown -> 404", s == 404, s)
s, r = call("GET", "/reports/work-jobs.csv", raw=True); check("work-jobs.csv has a header and rows", s == 200 and r.startswith(b"\xef\xbb\xbfjob_id,station") and r.count(b"\r\n") > 5)
s, r = call("GET", "/reports/pc-events.csv?station=CAM3_LOAD", raw=True); check("pc-events.csv", s == 200 and r.count(b"\r\n") > 20)
s, r = call("GET", "/server-events?after=0&limit=1000")
kinds = {i["kind"] for i in r["items"]} if s == 200 else set()
check("server events contain PC_EVENT and JOB_UPDATE", {"PC_EVENT", "JOB_UPDATE"} <= kinds, kinds)

# ---------- heartbeat detail and errors ----------
print("== heartbeat / errors ==")
hb = {"operating_status": "READY", "detail": {"pi_connected": True, "arduino_responding": True, "camera_live": True, "motor_mode": "IDLE", "cylinder_state": "FORWARD", "inlet_detected": False},
      "link_info": {"pi_host": "192.168.1.40", "control_port": 8775, "video_port": 8776, "protocol_version": 2, "app_version": "1.0.0"}}
s, r = call("POST", "/devices/CAM1-SUPPLY/heartbeat", hb)
sd = json.loads(r["status_detail_json"]) if s == 200 and r.get("status_detail_json") else {}
check("heartbeat with detail + link_info stored", s == 200 and sd.get("cylinder_state") == "FORWARD" and sd.get("pi_connected") is True and "reported_at" in sd and json.loads(r["link_info_json"])["control_port"] == 8775, (s, r))
s, r = call("POST", "/devices/CAM1-SUPPLY/heartbeat", {"detail": {"pi_connected": "yes"}}); check("heartbeat detail wrong type -> 422", s == 422, s)
s, r = call("POST", "/devices/CAM1-SUPPLY/heartbeat", {"detail": {"nope": True}}); check("heartbeat detail unknown key -> 422", s == 422, s)
s, r = call("POST", "/devices/CAM1-SUPPLY/heartbeat", None); check("heartbeat without body still works", s == 200, s)

er = {"error_id": f"ERR-{TAG}-2", "device_id": "CAM1-SUPPLY", "error_code": "WATCHDOG", "severity": "CRITICAL", "description": "아두이노 1.2초 통신 없음", "occurred_at": ts(-30)}
s1, e1 = call("POST", "/errors", er); s2, e2 = call("POST", "/errors", er)
check("error resend: 201 both, same row (idempotent)", s1 == 201 and s2 == 201 and e1["error_id"] == e2["error_id"] and e1["occurred_at"] == e2["occurred_at"], (s1, s2))
er2 = dict(er); er2["description"] = "다른 설명"
s, _ = call("POST", "/errors", er2); check("error same id other content -> 409", s == 409, s)
s, _ = call("POST", "/errors", dict(er, error_id=f"ERR-{TAG}-3", occurred_at="2026-11-24T01:00:00Z")); check("error ISO time -> 422", s == 422, s)
s, _ = call("PATCH", f"/errors/ERR-{TAG}-2/resolve", {"resolution": "복구", "resolved_at": ts(-60)}); check("resolved_at before occurred_at -> 422", s == 422, s)
s, r = call("PATCH", f"/errors/ERR-{TAG}-2/resolve", {"resolution": "복구", "resolved_at": ts(-10)})
check("resolve with PC time", s == 200 and r["resolved_at"][:17] == ts(-10)[:17], (s, r))
s, r = call("PATCH", f"/errors/ERR-{TAG}-2/resolve", {"resolution": "복구", "resolved_at": ts(-10)}); check("resolve again, same content -> 200", s == 200, s)

print(f"\n{passed} passed, {failed} failed")
sys.exit(1 if failed else 0)
