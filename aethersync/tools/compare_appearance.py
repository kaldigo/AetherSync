"""Join an AF sender and two AetherSync JSONL traces by content, never wall clock."""
import argparse
import json
from pathlib import Path


def read(path):
    events = []
    with path.open(encoding="utf-8") as stream:
        for i, line in enumerate(stream, 1):
            row = json.loads(line)
            if row.get("lost") or row["stage"] == "limit":
                raise ValueError(f"{path.name}:{i}: incomplete trace, repeat with a shorter session")
            events.append(row)
    return sorted(events, key=lambda event: event["seq"])


def files(data):
    return {f["game"]: f for f in data.get("files") or []}


def compare(af, sender, receiver, operation=None):
    desired = [r["data"] for r in receiver if r["stage"] == "desired"
               and (not operation or r["data"]["operation"] == operation)]
    if not desired:
        raise ValueError("No matching receiver operation. Check inbound, buffered and paused states.")
    target = desired[-1]
    op = target["operation"]
    events = [(r["stage"], r["data"]) for r in receiver if r["data"].get("operation") == op]
    confirmed = {r["data"]["operation"] for r in sender if r["stage"] == "sent" and r["data"]["sent"]}
    sends = [r for r in sender if r["stage"] == "outbound" and r["data"]["operation"] in confirmed
             and r["data"]["manifest"] == target["manifest"]]
    print("Receiver", op, "manifest", target["manifest"])
    print("Matching successful sends", len(sends))
    for row in sends:
        print(" ", row["utc"], row["data"]["operation"], row["data"]["route"],
              "different fields", [k for k in ("customize", "meta", "glamourer")
                                   if row["data"][k] != target[k]])
    inbound = [r for r in receiver if r["stage"] == "inbound" and r["data"]["manifest"] == target["manifest"]]
    print("Matching inbound states", len(inbound))
    for stage, data in events:
        if stage not in ("resolve", "desired"):
            print(stage, {k: v for k, v in data.items() if k not in ("files", "hashes", "operation")})
    if len(sends) == 1:
        # Local paths are opaque hashes on the sender. Only compare publications
        # for the last observed player collection, never preview collections.
        captures = [r for r in sender if r["seq"] < sends[0]["seq"] and r["stage"] == "capture"
                    and r["data"].get("kind") == "Player"]
        cutoff = (captures[-1] if captures else sends[0])["utc"]
        actors = [r["data"]["collection"] for r in af if r["utc"] <= cutoff and r["stage"] == "actor"
                  and r["data"]["index"] == 0 and r["data"]["found"]]
        if actors:
            layers = {}
            for r in af:
                d = r["data"]
                if r["utc"] <= cutoff and d.get("collection") == actors[-1] and r["stage"] in ("published", "removed"):
                    layers[d["layer"]] = files(d)
            if captures:
                captured = files(captures[-1]["data"])
                sent = files(sends[0]["data"])
                for layer, resources in layers.items():
                    for path, item in resources.items():
                        if path not in captured or item["local"] != captured[path]["local"]:
                            print("unobserved or overridden", layer, path)
                        elif captured[path]["omitted"]:
                            print("unhashed", layer, path)
                        elif path not in sent or sent[path]["hash"] != captured[path]["hash"].upper() or (
                                captured[path]["swap"] and sent[path]["swap"] != captured[path]["local"]):
                            print("capture differs from projection", layer, path)
            else:
                print("No preceding player capture")
        else:
            print("No local AF collection observation")
    else:
        print("No unique sender match. Inspect outbound and inbound snapshots individually.")
    for stage, data in events:
        if stage == "progress":
            for item in data["files"]:
                if item["status"] != "Resolved":
                    print("resolution", item["status"], item["game"])
    applied = next((files(d) for s, d in events if s == "collection" and d["status"] == "Applied"), None)
    loaded = next((files(d) for s, d in events if s == "readback" and d["valid"]), None)
    if applied is None or loaded is None:
        print("No comparable collection and valid readback for this operation")
    else:
        for path, item in files(target).items():
            if path not in applied:
                print("absent from prepared map", path)
            elif path not in loaded:
                print("not observed at readback", path)
            elif applied[path]["local"] != loaded[path]["local"] and not item["swap"]:
                print("different local resource", path)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("aetherform_sender", "sync_sender", "sync_receiver"):
        parser.add_argument(name, type=Path)
    parser.add_argument("--operation", help="receiver desired operation UUID (default last)")
    args = parser.parse_args()
    compare(read(args.aetherform_sender), read(args.sync_sender), read(args.sync_receiver), args.operation)
