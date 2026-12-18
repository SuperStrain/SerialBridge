#!/usr/bin/env python3
"""Read SerialBridge history without opening a serial TCP session."""
import argparse
import datetime as dt
import json
import os
import random
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

# Default token matches SerialBridge factory settings.
DEFAULT_TOKEN = "sb-history-token"
# 429 backoff budget: the server allows 30s queries, so a client waiting for a
# slot may need to outlast two of them. Bounded, jittered, never infinite.
RETRY_BUDGET_SECONDS = 45.0
MAX_RETRIES = 20


def utc_ms(value):
    parsed = dt.datetime.fromisoformat(value.replace("Z", "+00:00"))
    if parsed.tzinfo is None:
        raise ValueError("timestamps must include a timezone")
    return int(parsed.timestamp() * 1000)


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--host", default="127.0.0.1", help="same host IP as the serial TCP service; defaults to localhost")
    p.add_argument("--api-port", type=int, default=8765)
    p.add_argument("--https", action="store_true")
    p.add_argument("--mapping-port", type=int)
    p.add_argument("--mapping-id")
    p.add_argument("action", choices=["list", "range", "read", "search", "tail", "context", "stats", "capabilities"])
    p.add_argument("--start")
    p.add_argument("--end")
    p.add_argument("--last")
    p.add_argument("--keyword")
    p.add_argument("--keywords")
    p.add_argument("--exclude")
    p.add_argument("--operator", choices=["and", "or"])
    p.add_argument("--count-only", action="store_true")
    p.add_argument("--anchor", choices=["now", "latest"], default="latest")
    p.add_argument("--limit", type=int, default=500)
    p.add_argument("--record-id")
    p.add_argument("--utc-ms", type=int)
    p.add_argument("--before", type=int)
    p.add_argument("--before-lines", type=int)
    p.add_argument("--after-lines", type=int)
    p.add_argument("--buckets", type=int)
    p.add_argument("--max-bytes", type=int)
    p.add_argument("--max-matches", type=int)
    p.add_argument("--order", choices=["asc", "desc"])
    p.add_argument("--max-records", type=int)
    p.add_argument("--regex", action="store_true",
                   help="treat --keyword as a regular expression")
    p.add_argument("--case-sensitive", action="store_true")
    p.add_argument("--no-timestamp", action="store_true",
                   help="print raw line text without a timestamp prefix")
    p.add_argument("--capture")
    p.add_argument("--overflow-file", help="save records omitted by stdout budget as JSONL")
    p.add_argument("--format", choices=["text", "json", "jsonl"], default="text")
    p.add_argument("--max-output-lines", type=int, default=2000)
    p.add_argument("--pagination", choices=["auto", "cursor", "offset"], default="auto")
    p.add_argument("--cursor")
    p.add_argument("--offset", type=int, default=0)
    p.add_argument("--one-page", action="store_true")
    p.add_argument("--token", help="access token; overrides $SERIALBRIDGE_HISTORY_TOKEN (default: sb-history-token)")
    p.add_argument("--max-output-bytes", type=int, default=65536)
    args = p.parse_args()
    token = args.token or os.environ.get("SERIALBRIDGE_HISTORY_TOKEN") or DEFAULT_TOKEN
    if not args.https and args.host not in ("127.0.0.1", "localhost", "::1"):
        print("WARNING: plaintext HTTP over LAN; use --https via an encrypted tunnel on untrusted networks",
              file=sys.stderr)
    if args.max_output_bytes < (3 if args.format == "json" else 1) or args.max_output_lines < 1 or args.offset < 0:
        p.error("invalid output limit")
    if args.mapping_id and args.mapping_port is not None:
        p.error("select only one mapping identifier")
    if args.mapping_port is not None and not 1 <= args.mapping_port <= 65535:
        p.error("invalid mapping port")
    if not 1 <= args.api_port <= 65535:
        p.error("invalid API port")
    if args.last and (args.start or args.end):
        p.error("--last conflicts with --start/--end")
    if args.cursor and (args.offset or args.pagination == "offset" or args.last):
        p.error("--cursor conflicts with --offset, --pagination offset or --last")
    if args.count_only and args.action != "search":
        p.error("--count-only requires search")
    if args.max_matches is not None and (args.action != "search" or not 1 <= args.max_matches <= 1000000):
        p.error("--max-matches requires search and a value from 1 to 1000000")
    if args.max_bytes is not None and not 4096 <= args.max_bytes <= 524288:
        p.error("--max-bytes must be between 4096 and 524288")
    if args.buckets is not None and not 1 <= args.buckets <= 256:
        p.error("--buckets must be between 1 and 256")
    for name in ("before_lines", "after_lines"):
        value = getattr(args, name)
        if value is not None and not 0 <= value <= (100 if args.action == "search" else 2000):
            p.error(name + " out of range")
    if args.limit < (0 if args.action == "tail" else 1) or args.limit > 2000:
        p.error("--limit out of range")
    if args.max_records is not None and not 0 <= args.max_records <= 2000:
        p.error("--max-records must be between 0 and 2000")
    if args.action == "context" and not (args.record_id or args.utc_ms is not None):
        p.error("context requires --record-id or --utc-ms")
    if args.overflow_file and args.capture:
        p.error("--overflow-file and --capture are mutually exclusive")
    if args.order and args.action not in ("read", "search"):
        p.error("--order requires read or search")
    params = {}
    if args.mapping_id:
        params["mapping_id"] = args.mapping_id
    elif args.mapping_port:
        params["mapping_port"] = args.mapping_port
    elif args.action not in ("list", "capabilities"):
        p.error("select a mapping")
    if args.keyword and len(args.keyword.encode()) > 256:
        p.error("keyword too long")

    def request(action, query, optional=False):
        scheme = "https" if args.https else "http"
        url = f"{scheme}://{args.host}:{args.api_port}/api/v1/history/{action}?" + urllib.parse.urlencode(query)
        req = urllib.request.Request(url, headers={"Authorization": "Bearer " + token})
        spent = 0.0
        for attempt in range(MAX_RETRIES):
            try:
                with urllib.request.urlopen(req, timeout=45) as response:
                    return json.load(response)
            except urllib.error.HTTPError as exc:
                detail = exc.read().decode("utf-8", "replace").strip()
                if optional and exc.code == 404:
                    return None
                if exc.code == 429 and attempt + 1 < MAX_RETRIES:
                    # 指数退避 + 随机抖动（并发客户端不同步），总预算封顶：
                    # 服务端单个查询最长 30 秒，预算需能熬过两个慢查询。
                    try:
                        base = float(exc.headers.get("Retry-After", "1"))
                    except ValueError:
                        base = 1
                    base = max(0.1, min(10.0, base))
                    delay = base * (2 ** min(attempt, 5)) * (1 + random.uniform(0, 0.25))
                    if spent + delay > RETRY_BUDGET_SECONDS:
                        break
                    spent += delay
                    time.sleep(delay)
                    continue
                raise SystemExit(f"request failed ({exc.code}): {detail}") from None
        raise SystemExit(
            f"request failed (429): server busy for {RETRY_BUDGET_SECONDS:.0f}s "
            f"(2 concurrent query slots, each up to 30s); retry later or reduce concurrency") from None

    for key in ("keywords", "exclude", "operator", "record_id", "utc_ms",
                "before", "before_lines", "after_lines", "buckets", "max_bytes", "max_matches", "max_records", "order"):
        value = getattr(args, key)
        if value is not None:
            params[key] = value
    if args.count_only:
        params["count_only"] = "1"
    if args.action in ("list", "range", "capabilities", "tail", "context"):
        if args.action == "tail":
            params["limit"] = args.limit
        result = request("mappings" if args.action == "list" else args.action, params)
        # tail/context 一次性返回全量记录：--capture 同样落盘为 JSONL，
        # stdout 仍打印完整信封（保持既有输出形状）。
        if args.capture and isinstance(result, dict) and result.get("records"):
            with open(args.capture, "wb") as f:
                for row in result["records"]:
                    f.write((json.dumps(row, ensure_ascii=False) + "\n").encode("utf-8"))
        print(json.dumps(result, ensure_ascii=False))
        return 2 if isinstance(result, dict) and (result.get("truncated") or result.get("status") == "partial") else 0
    available = request("range", params)
    if not args.cursor and available["earliest_utc_ms"] is None:
        print("No available history", file=sys.stderr)
        return 2 if available.get("known_missing_data") or available.get("evicted") else 0
    end = utc_ms(args.end) if args.end else (int(dt.datetime.now(dt.timezone.utc).timestamp() * 1000) if args.anchor == "now" else available["latest_utc_ms"])
    if args.cursor:
        start = utc_ms(args.start) if args.start else None
        end = utc_ms(args.end) if args.end else None
    elif args.last:
        unit = args.last[-1]
        multiplier = {"s": 1, "m": 60, "h": 3600, "d": 86400}.get(unit)
        if not multiplier:
            p.error("--last requires s, m, h or d")
        duration = int(args.last[:-1])
        if duration <= 0 or duration * multiplier > 365 * 86400:
            p.error("--last must be positive and at most 365 days")
        start = end - duration * multiplier * 1000
    else:
        if not args.start:
            p.error("specify --start or --last")
        start = utc_ms(args.start)
    if start is not None and end is not None and start > end:
        p.error("invalid range")
    params.update(limit=args.limit, offset=args.offset)
    if start is not None:
        params["start"] = start
    if end is not None:
        params["end"] = end
    if args.action in ("read", "search"):
        needs_cursor = args.order == "desc" or (args.action == "search" and any(v is not None for v in (args.before_lines, args.after_lines, args.max_matches)))
        if needs_cursor and (args.offset or args.pagination == "offset"):
            p.error("requested features require cursor pagination")
        if needs_cursor:
            capabilities = request("capabilities", {}, optional=True)
            required = []
            if args.order == "desc":
                required.append("descending")
            if args.action == "search" and (args.before_lines is not None or args.after_lines is not None):
                required.append("search_context")
            if args.max_matches is not None:
                required.append("max_matches")
            if not capabilities or any(feature not in capabilities.get("features", []) for feature in required):
                p.error("server does not advertise requested query features")
            params["pagination"] = "cursor"
        if args.cursor:
            params.update(pagination="cursor", cursor=args.cursor, offset=0)
        elif args.pagination == "cursor":
            params["pagination"] = "cursor"
        elif args.pagination == "auto" and args.offset == 0 and not needs_cursor and not args.one_page:
            # 一次性查询不签发服务端游标：空闲游标位只有 4 个，
            # 连续多次 --one-page 查询若都占位，会把可续页查询挤成 cursor_capacity。
            capabilities = request("capabilities", {}, optional=True)
            if capabilities and "cursor" in capabilities.get("pagination", []):
                params["pagination"] = "cursor"
        if params.get("pagination") == "cursor" and args.offset:
            p.error("cursor pagination cannot use offset")
    if args.keyword:
        params["keyword"] = args.keyword
    if args.regex:
        params["regex"] = "1"
    if args.case_sensitive:
        params["case"] = "1"
    if args.action == "search" and not (args.keyword or args.keywords):
        p.error("--keyword required")
    if args.action == "stats":
        result = request(args.action, params)
        print(json.dumps(result, ensure_ascii=False))
        return 2 if result.get("truncated") or result.get("status") == "partial" else 0
    if args.count_only:
        total = 0
        while True:
            page = request(args.action, params)
            total += page.get("matched_count") or 0
            next_cursor = page.get("next_cursor")
            if not next_cursor or args.one_page:
                page["matched_count"] = total
                print(json.dumps(page, ensure_ascii=False))
                return 2 if page.get("truncated") or page.get("status") == "partial" else 0
            params.update(cursor=next_cursor, pagination="cursor", offset=0)
    output = open(args.capture, "ab" if args.cursor or args.offset else "wb") if args.capture else None
    overflow = None
    overflow_path = args.overflow_file
    remaining = args.max_output_bytes - (3 if args.format == "json" else 0)
    remaining_lines = args.max_output_lines
    truncated = False
    incomplete = False
    collected = []
    def metadata(page, **extra):
        info = {k: v for k, v in page.items() if k != "records"}
        info.update(extra)
        print(json.dumps(info, ensure_ascii=False), file=sys.stderr)
    try:
        while True:
            # Preserve all fetched rows that exceed the stdout budget. Server
            # cursors resume after the entire fetched page, not the printed prefix.
            if not output:
                params["limit"] = min(args.limit, remaining_lines)
                if remaining >= 4096:
                    params["max_bytes"] = min(args.max_bytes or 524288, remaining)
            page = request(args.action, params)
            omitted = 0
            for row in page["records"]:
                if args.format in ("json", "jsonl"):
                    data = (json.dumps(row, ensure_ascii=False) + "\n").encode("utf-8")
                elif args.no_timestamp:
                    data = (row["text"] + "\n").encode("utf-8")
                else:
                    stamp = dt.datetime.fromtimestamp(row["utc_ms"] / 1000, dt.timezone.utc).isoformat()
                    data = (f"[{stamp}] {row['text']}\n").encode("utf-8")
                if output:
                    output.write(data)
                if len(data) <= remaining and remaining_lines > 0 and not truncated:
                    if args.format == "json":
                        collected.append(row)
                    else:
                        sys.stdout.buffer.write(data)
                    remaining -= len(data)
                    remaining_lines -= 1
                else:
                    truncated = True
                    omitted += 1
                    if not output:
                        if overflow is None:
                            if overflow_path:
                                overflow = open(overflow_path, "xb")
                            else:
                                import tempfile
                                fd, overflow_path = tempfile.mkstemp(prefix="serialbridge-overflow-", suffix=".jsonl")
                                overflow = os.fdopen(fd, "wb")
                        overflow.write((json.dumps(row, ensure_ascii=False) + "\n").encode("utf-8"))
            if overflow:
                overflow.flush()
            if output:
                output.flush()
            metadata(page, local_omitted_records=omitted,
                     overflow_file=overflow_path if overflow else None,
                     capture_file=args.capture if output else None)
            cursor = page.get("next_cursor")
            offset = page.get("next_offset")
            if not cursor and offset is None:
                incomplete = bool(page.get("truncated") or page.get("status") == "partial")
                break
            if args.one_page or (not output and (truncated or remaining_lines == 0 or remaining < 4096)):
                incomplete = True
                break
            if page.get("truncated_reason") == "record_too_large" and not page["records"]:
                incomplete = True
                break
            if cursor:
                if cursor == params.get("cursor"):
                    raise RuntimeError("cursor made no progress")
                params.update(cursor=cursor, pagination="cursor", offset=0)
            elif offset <= params.get("offset", 0):
                raise RuntimeError("offset made no progress")
            else:
                params["offset"] = offset
    finally:
        if output:
            output.close()
        if overflow:
            overflow.close()
    if args.format == "json":
        print(json.dumps(collected, ensure_ascii=False, separators=(",", ":")))
    return 2 if incomplete or truncated else 0


if __name__ == "__main__":
    # 与 stdout.buffer 的 UTF-8 JSONL/文本输出保持一致；不依赖 Windows ANSI 代码页。
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            stream.reconfigure(encoding="utf-8", errors="replace")
    try:
        sys.exit(main())
    except (OSError, ValueError, RuntimeError) as exc:
        print(str(exc), file=sys.stderr)
        sys.exit(2)
