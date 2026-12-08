"""Bound the Command Center view of a saved town_posture_interest.score() result."""
from __future__ import annotations

SCOPE = ("in_scope", "out_of_scope", "unknown")
DELIVERY = ("direct_target_ready", "direct_target_held", "outside_direct_targets", "unknown")


def _text(value, limit=240):
    if value is None:
        return None
    if not isinstance(value, str):
        raise ValueError("expected text")
    return value if len(value) <= limit else value[:limit - 1] + "…"


def _player(value):
    if value is not None and (type(value) is not int or not -(2**31) <= value < 2**31):
        raise ValueError("invalid public player")
    return value


def _counts(table, fields):
    result = {}
    for outcome in ("posture_matches", "posture_differs"):
        row = {key: table[outcome][key] for key in fields}
        if any(type(count) is not int or not 0 <= count < 2**63 for count in row.values()):
            raise ValueError("invalid posture count")
        result[outcome] = row
    return result


def _mismatch(row):
    result = {key: _text(row[key]) for key in ("description_id", "server_object_id", "status", "reason",
                                               "delivery_eligibility")}
    for key in ("source", "planned", "state", "hold", "hold_all", "baseline_pending"):
        if key in row:
            if row[key] is not None and type(row[key]) is not bool:
                raise ValueError("invalid recorder membership flag")
            result[key] = row[key]
    return result


def _bound(boundary, role, include_reports):
    observation = boundary["peers"].get(role, {})
    process = boundary.get("server_process")
    if process is not None and not (isinstance(process, list) and len(process) == 2
            and type(process[0]) is int and 0 < process[0] < 2**32
            and type(process[1]) in (int, float) and 0 < process[1] < 2**53):
        raise ValueError("invalid server process")
    result = {"started_utc": _text(boundary["started_utc"], 64), "ended_utc": _text(boundary["ended_utc"], 64),
              "server_process": process, "player": _player(observation.get("player")),
              "joined": _text(observation.get("joined"), 64), "error": _text(observation.get("error"))}
    raw = observation.get("report")
    if include_reports and raw is not None:
        if not isinstance(raw, str) or len(raw) > 32768:
            raise ValueError("invalid recorder report")
        result["report"] = raw
    return result


def project(record, player, limit, include_reports):
    if not isinstance(record, dict) or type(record.get("schema_version")) is not int or record["schema_version"] != 1:
        raise ValueError("unsupported interest artifact")
    clients = {}
    for role in ("client1", "client2"):
        peer = record["clients"].get(role)
        if peer is None:
            continue
        peer_id = _player(peer["player"])
        if player is not None and peer_id != player:
            continue
        rows = peer["mismatches"]
        if not isinstance(rows, list):
            raise ValueError("invalid mismatch list")
        before, after = (_bound(record[edge], role, include_reports) for edge in ("before", "after"))
        if peer_id is not None and (before["player"] != peer_id or after["player"] != peer_id
                                    or before["joined"] != after["joined"]):
            raise ValueError("player bound does not match selected role")
        clients[role] = {"player": peer_id, "counts": _counts(peer["counts"], SCOPE),
                         "delivery_eligibility": _counts(peer["delivery_eligibility"], DELIVERY),
                         "mismatch_count": len(rows), "mismatches": [_mismatch(row) for row in rows[:limit]],
                         "evidence_error": _text(peer.get("evidence_error")), "before": before, "after": after}
    return {"status": "captured" if clients else "no_matching_capture", "clients": clients,
            "native_started_utc": _text(record["native_started_utc"], 64),
            "native_ended_utc": _text(record["native_ended_utc"], 64), "basis": _text(record["basis"], 400)}
