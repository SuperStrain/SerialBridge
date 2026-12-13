#!/usr/bin/env python3
"""Read SerialBridge history without opening a serial TCP session."""
import argparse
import datetime as dt
import json
import os
import sys
import urllib.error
import urllib.parse
import urllib.request

# Default access token: mirrors SerialBridge AppSettings.DefaultReplayApiToken.
DEFAULT_TOKEN = "sb-history-token"


def utc_ms(value):
    parsed = dt.datetime.fromisoformat(value.replace("Z", "+00:00"))
    if parsed.tzinfo is None:
        raise ValueError("timestamps must include a timezone")
    return int(parsed.timestamp() * 1000)


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--host", default="127.0.0.1")
    p.add_argument("--api-port", type=int, default=8765)
    p.add_argument("--https", action="store_true")
    p.add_argument("--mapping-port", type=int)
    p.add_argument("--mapping-id")
    p.add_argument("action", choices=["list", "range", "read", "search"])
    p.add_argument("--start")
    p.add_argument("--end")
    p.add_argument("--last")
    p.add_argument("--keyword")
    p.add_argument("--regex", action="store_true",
                   help="treat --keyword as a regular expression")
    p.add_argument("--case-sensitive", action="store_true")
    p.add_argument("--no-timestamp", action="store_true",
                   help="print raw line text without a timestamp prefix")
    p.add_argument("--capture")
    p.add_argument("--token", help=f"access token; default {DEFAULT_TOKEN} or $SERIALBRIDGE_HISTORY_TOKEN")
    p.add_argument("--max-output-bytes", type=int, default=65536)
    args = p.parse_args()
    token = args.token or os.environ.get("SERIALBRIDGE_HISTORY_TOKEN") or DEFAULT_TOKEN
    if not args.https and args.host not in ("127.0.0.1", "localhost", "::1"):
        print("WARNING: plaintext HTTP over LAN; use --https via an encrypted tunnel on untrusted networks",
              file=sys.stderr)
    if args.max_output_bytes < 1:
        p.error("invalid output limit")
    params = {}
    if args.mapping_id:
        params["mapping_id"] = args.mapping_id
    elif args.mapping_port:
        params["mapping_port"] = args.mapping_port
    elif args.action != "list":
        p.error("select a mapping")
    if args.keyword and len(args.keyword.encode()) > 256:
        p.error("keyword too long")

    def request(action, query):
        scheme = "https" if args.https else "http"
        url = f"{scheme}://{args.host}:{args.api_port}/api/v1/history/{action}?" + urllib.parse.urlencode(query)
        req = urllib.request.Request(url, headers={"Authorization": "Bearer " + token})
        try:
            with urllib.request.urlopen(req, timeout=35) as response:
                return json.load(response)
        except urllib.error.HTTPError as exc:
            detail = exc.read().decode("utf-8", "replace").strip()
            raise SystemExit(f"request failed ({exc.code}): {detail}") from None

    if args.action in ("list", "range"):
        print(json.dumps(request("mappings" if args.action == "list" else "range", params), ensure_ascii=False))
        return 0
    available = request("range", params)
    if available["earliest_utc_ms"] is None:
        print("No available history", file=sys.stderr)
        return 0
    end = utc_ms(args.end) if args.end else available["latest_utc_ms"]
    if args.last:
        unit = args.last[-1]
        multiplier = {"s": 1, "m": 60, "h": 3600}.get(unit)
        if not multiplier:
            p.error("--last requires s, m or h")
        duration = int(args.last[:-1])
        if duration <= 0:
            p.error("--last must be positive")
        start = end - duration * multiplier * 1000
    else:
        if not args.start:
            p.error("specify --start or --last")
        start = utc_ms(args.start)
    if start > end:
        p.error("invalid range")
    params.update(start=max(start, available["earliest_utc_ms"]), end=end, limit=500, offset=0)
    if args.keyword:
        params["keyword"] = args.keyword
    if args.regex:
        params["regex"] = "1"
    if args.case_sensitive:
        params["case"] = "1"
    if args.action == "search" and not args.keyword:
        p.error("--keyword required")
    output = open(args.capture, "wb") if args.capture else None
    remaining = args.max_output_bytes
    truncated = False
    try:
        while True:
            page = request(args.action, params)
            for row in page["records"]:
                if args.no_timestamp:
                    data = (row["text"] + "\n").encode("utf-8")
                else:
                    stamp = dt.datetime.fromtimestamp(row["utc_ms"] / 1000, dt.timezone.utc).isoformat()
                    data = (f"[{stamp}] {row['text']}\n").encode("utf-8")
                if output:
                    output.write(data)
                if len(data) <= remaining:
                    sys.stdout.buffer.write(data)
                    remaining -= len(data)
                else:
                    truncated = True
                    remaining = 0
            offset = page.get("next_offset")
            if offset is None:
                if page.get("truncated"):
                    # 服务端查询超时且没有可续读的位置（truncated 与 next_offset 为空同时出现）
                    raise RuntimeError("server-side query timed out before returning any records for this page; "
                                       "narrow the time range or simplify the keyword")
                break
            if not output and remaining == 0:
                truncated = True
                break
            if offset <= params["offset"]:
                raise RuntimeError("server-side query made no progress (timed out); "
                                   "narrow the time range or simplify the keyword")
            params["offset"] = offset
    finally:
        if output:
            output.close()
    if truncated:
        print("Output truncated; use --capture for complete results.", file=sys.stderr)
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (OSError, ValueError, RuntimeError) as exc:
        print(str(exc), file=sys.stderr)
        sys.exit(2)
