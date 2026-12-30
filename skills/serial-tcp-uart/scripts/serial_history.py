#!/usr/bin/env python3
"""Read SerialBridge history without opening a serial TCP session."""
import argparse
import datetime as dt
import http.client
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


def compact(value):
    return json.dumps(value, ensure_ascii=False, separators=(",", ":"))


def emit(value, budget=None):
    data = (compact(value) + "\n").encode("utf-8")
    if budget is not None and len(data) > budget:
        raise ValueError(f"JSON requires {len(data)} bytes; increase --max-output-bytes or narrow the query")
    sys.stdout.buffer.write(data)


def write_metadata(info):
    # stdout is binary-buffered. Drain it before stderr can overtake the records.
    sys.stdout.buffer.flush()
    print(compact(info), file=sys.stderr, flush=True)


def duration_ms(value):
    factor = {"s": 1, "m": 60, "h": 3600, "d": 86400}.get(value[-1:])
    if not factor or not value[:-1].isdigit() or int(value[:-1]) <= 0:
        raise ValueError("expected a positive duration in s, m, h or d")
    return int(value[:-1]) * factor * 1000


def summarize_legacy_range(result, query):
    """Mirror summary=1 when an older server ignores the new parameters."""
    gaps = result.pop("gaps")
    minimum = query.get("min_gap_ms", 60000)

    def length(gap):
        return gap["end_utc_ms"] - gap["start_utc_ms"]

    selected = [g for g in gaps if length(g) >= minimum
                and ("start" not in query or (g["end_utc_ms"] >= query["start"]
                                              and g["start_utc_ms"] <= query["end"]))]
    result.update(gap_threshold_ms=minimum, filtered_gap_count=len(selected),
                  gaps_ge_5min=sum(length(g) >= 300000 for g in selected),
                  longest_gap=max(selected, key=length, default=None),
                  gaps_included=bool(query.get("include_gaps")))
    if result["gaps_included"]:
        offset = query["gap_offset"]
        end = offset + query["gap_limit"]
        result.update(gaps=selected[offset:end], gap_offset=offset,
                      next_gap_offset=end if end < len(selected) else None)
    if "loss_intervals" in result:
        loss = result["loss_intervals"]
        result["loss_interval_count"] = len(loss)
        if len(loss) > 5 and not query.get("include_loss"):
            del result["loss_intervals"]
            result.update(loss_first_utc_ms=min(item["first_utc_ms"] for item in loss),
                          loss_last_utc_ms=max(item["last_utc_ms"] for item in loss))


def summarize_stats(result):
    # Only remove values derivable from totals, or the optional per-bucket times.
    single = result.get("bucket_count") == 1
    if single:
        result.pop("lines_by_bucket", None)
        result.pop("raw_bytes_by_bucket", None)
    for term in result.get("keywords", []):
        term.pop("first_utc_ms_by_bucket", None)
        term.pop("last_utc_ms_by_bucket", None)
        if single or term.get("matching_lines") == 0:
            term.pop("matches_by_bucket", None)
    result["bucket_times_included"] = False


def render_row(row, args, day, anchor):
    if args.format in ("json", "jsonl"):
        return (compact(row) + "\n").encode("utf-8"), day
    prefix = ""
    if not args.no_timestamp:
        seconds, ms = divmod(row["utc_ms"], 1000)
        stamp = dt.datetime.fromtimestamp(seconds, dt.timezone.utc).replace(microsecond=ms * 1000)
        if args.format == "agent":
            date = f"{stamp.date()} UTC " if day != stamp.date() else ""
            day = stamp.date()
            prefix = f"[{date}{stamp:%H:%M:%S}.{ms:03d}] "
        else:
            prefix = f"[{stamp.isoformat()}] "
    if args.format == "agent":
        if row.get("complete") is False:
            prefix += "[incomplete] "
        marked = row is anchor or (args.action == "search" and (args.before_lines or args.after_lines)
                                   and row.get("is_match"))
        if marked:
            prefix += "> "
        if (marked or args.show_ids) and row.get("record_id"):
            prefix += row["record_id"] + " "
    return (prefix + row["text"] + "\n").encode("utf-8"), day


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
    p.add_argument("--limit", type=int, help="tail defaults to 50, read/search page size to 500")
    p.add_argument("--full", action="store_true", help="original full envelopes, arrays and page metadata")
    p.add_argument("--include-gaps", action="store_true", help="range: show a page of gaps")
    p.add_argument("--include-loss", action="store_true", help="range: include all retained loss intervals")
    p.add_argument("--min-gap", help="range: filter gaps by duration, minimum 60s")
    p.add_argument("--gap-limit", type=int)
    p.add_argument("--gap-offset", type=int)
    p.add_argument("--show-ids", action="store_true", help="include record IDs in agent output")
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
    p.add_argument("--format", choices=["agent", "text", "json", "jsonl"])
    p.add_argument("--max-output-lines", type=int, default=2000)
    p.add_argument("--pagination", choices=["auto", "cursor", "offset"], default="auto")
    p.add_argument("--cursor")
    p.add_argument("--offset", type=int, default=0)
    p.add_argument("--one-page", action="store_true")
    p.add_argument("--token", help="access token; overrides $SERIALBRIDGE_HISTORY_TOKEN (default: sb-history-token)")
    p.add_argument("--max-output-bytes", type=int, help="stdout byte budget for records (default 65536)")
    args = p.parse_args()
    neighborhood = args.action in ("tail", "context")
    gap_options = args.include_gaps or args.min_gap or args.gap_limit is not None or args.gap_offset is not None
    if args.action != "range" and (gap_options or args.include_loss):
        p.error("gap and loss options require range")
    if args.limit is None:
        args.limit = 50 if args.action == "tail" and not args.full else 500
    if args.format is None:
        args.format = "text" if args.no_timestamp or args.full else "agent"
        if neighborhood and args.full:
            args.format = "json"
    explicit_budget = args.max_output_bytes
    if explicit_budget is None:
        args.max_output_bytes = sys.maxsize if args.full and neighborhood else 65536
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
                if exc.code == 404 and "last" in query and "no_history" in detail:
                    available = request("range", dict(mapping, summary=1))
                    print("No available history", file=sys.stderr)
                    raise SystemExit(2 if available.get("known_missing_data") or available.get("evicted") else 0)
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

    mapping = params.copy()
    for key in ("keywords", "exclude", "operator", "record_id", "utc_ms",
                "before", "before_lines", "after_lines", "buckets", "max_bytes", "max_matches", "max_records", "order"):
        value = getattr(args, key)
        if value is not None:
            params[key] = value
    if args.count_only:
        params["count_only"] = "1"

    if args.action == "range":
        query = params.copy()
        if bool(args.start) != bool(args.end) or args.last:
            p.error("range accepts paired --start and --end")
        if args.full and (args.start or gap_options or args.include_loss):
            p.error("--full returns the original unfiltered range")
        if args.start:
            query.update(start=utc_ms(args.start), end=utc_ms(args.end))
            if query["start"] > query["end"]:
                p.error("invalid range")
        if args.min_gap:
            query["min_gap_ms"] = duration_ms(args.min_gap)
            if not 60000 <= query["min_gap_ms"] <= 2**63 - 1:
                p.error("--min-gap must be at least 60s and fit signed milliseconds")
        if args.include_gaps or args.gap_limit is not None or args.gap_offset is not None:
            limit = 50 if args.gap_limit is None else args.gap_limit
            offset = args.gap_offset or 0
            if not 1 <= limit <= 2000 or not 0 <= offset <= 2147483647:
                p.error("invalid gap limit or offset")
            query.update(include_gaps=1, gap_limit=min(limit, args.max_output_lines), gap_offset=offset)
        if args.include_loss:
            query["include_loss"] = 1
        if not args.full:
            query["summary"] = 1
        result = request("range", query)
        if not args.full and "gaps_included" not in result and "gaps" in result:
            summarize_legacy_range(result, query)
        emit(result, explicit_budget)
        return 2 if result.get("next_gap_offset") is not None else 0

    if args.action in ("list", "capabilities"):
        result = request("mappings" if args.action == "list" else args.action, params)
        if args.action == "list" and mapping and not args.full:
            result = [m for m in result if
                      (args.mapping_port and m["tcp_port"] == args.mapping_port) or
                      (args.mapping_id and m["mapping_id"].lower() == args.mapping_id.lower())]
        if args.action == "capabilities" and not args.full:
            result.pop("parameters", None)
        emit(result, explicit_budget)
        return 0

    if args.action == "tail":
        params["limit"] = args.limit
    capabilities = None

    def discover():
        nonlocal capabilities
        if capabilities is None:
            capabilities = request("capabilities", {}, optional=True) or {}
        return capabilities

    if not neighborhood:
        start = utc_ms(args.start) if args.start else None
        end = utc_ms(args.end) if args.end else None
        if not args.cursor:
            if not args.last and start is None:
                p.error("specify --start or --last")
            duration = duration_ms(args.last) if args.last else None
            if duration and duration > 365 * 86400000:
                p.error("--last must be at most 365 days")
            if end is None and args.anchor == "now":
                end = int(dt.datetime.now(dt.timezone.utc).timestamp() * 1000)
            if duration and end is None and "relative_time" in discover().get("features", []):
                params.update(last=args.last, anchor="latest")
            else:
                if end is None:
                    # Open-ended absolute ranges and old servers need a latest timestamp.
                    available = request("range", dict(mapping, summary=1))
                    end = available["latest_utc_ms"]
                    if end is None:
                        print("No available history", file=sys.stderr)
                        return 2 if available.get("known_missing_data") or available.get("evicted") else 0
                if duration:
                    start = end - duration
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
            required = []
            if args.order == "desc":
                required.append("descending")
            if args.action == "search" and (args.before_lines is not None or args.after_lines is not None):
                required.append("search_context")
            if args.max_matches is not None:
                required.append("max_matches")
            features = discover().get("features", [])
            if any(feature not in features for feature in required):
                p.error("server does not advertise requested query features")
            params["pagination"] = "cursor"
        if args.cursor:
            params.update(pagination="cursor", cursor=args.cursor, offset=0)
        elif args.pagination == "cursor":
            params["pagination"] = "cursor"
        elif args.pagination == "auto" and args.offset == 0 and not needs_cursor and not args.one_page:
            # 一次性查询不签发服务端游标：空闲游标位只有 4 个，
            # 连续多次 --one-page 查询若都占位，会把可续页查询挤成 cursor_capacity。
            if "cursor" in discover().get("pagination", []):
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
        if not args.full:
            summarize_stats(result)
        emit(result, explicit_budget)
        return 2 if result.get("truncated") or result.get("status") == "partial" else 0

    return output_pages(args, params, request, neighborhood)


def visible_window(rows, args, anchor, budget):
    """Keep a contiguous neighborhood, preferring the anchor or the newest tail."""
    if not rows:
        return 0, 0
    center = rows.index(anchor) if anchor is not None else len(rows) - 1
    sizes = [0]
    day = None
    for row in rows:
        data, day = render_row(row, args, day, anchor)
        sizes.append(sizes[-1] + len(data))
    # The first visible row must include its date even if earlier rows were omitted.
    left, right = 0, len(rows)
    while left < right:
        first, _ = render_row(rows[left], args, None, anchor)
        size = len(first) + sizes[right] - sizes[left + 1] - int(args.format == "json")
        if right - left <= args.max_output_lines and size <= budget:
            break
        if center - left > right - 1 - center:
            left += 1
        else:
            right -= 1
    return left, right


def output_pages(args, params, request, neighborhood):
    """Consume a fixed query, reporting the last usable continuation on local stops."""
    output = overflow = None
    overflow_path = args.overflow_file
    remaining = args.max_output_bytes
    remaining_lines = args.max_output_lines
    envelope = neighborhood and args.format == "json"
    if args.format == "json" and not envelope:
        remaining -= 3  # [] and newline
    collected = []
    pending_reports = []
    day = None
    pages = returned = omitted = matches = 0
    has_matches = False
    incomplete = False
    first_visible = 0
    last = None
    risks = {}

    def emit_array():
        emit(collected)
        for info in pending_reports:
            write_metadata(info)

    def report(page, skipped):
        info = {k: v for k, v in page.items() if k != "records"}
        info.update(local_omitted_records=skipped,
                    overflow_file=overflow_path if overflow else None,
                    capture_file=args.capture if output else None)
        if skipped:
            if neighborhood:
                info["local_start_index"] = first_visible
            info.update(status="partial", truncated=True)
            if not info.get("truncated_reason"):
                info["truncated_reason"] = "local_output_limit"
        if not args.full:
            info.update(risks, returned_count=returned)
            if pages > 1:
                info["pages"] = pages
            if has_matches:
                info["matched_count"] = matches
            if info.get("end") == info.get("requested_end"):
                info.pop("end", None)
            if info.get("truncated_note") == info.get("truncated_reason"):
                info.pop("truncated_note", None)
            for key in ("truncated_note", "truncated_reason", "next_offset", "next_cursor",
                        "overflow_file", "capture_file", "anchor_found", "matched_count"):
                if info.get(key) is None or info.get(key) == "":
                    info.pop(key, None)
        if args.count_only:
            info["matched_count"] = matches
            if args.full:
                info = dict(page, matched_count=matches)
            else:
                for key in ("order", "returned_count", "local_omitted_records"):
                    info.pop(key, None)
            emit(info, args.max_output_bytes)
        elif args.full and args.format == "json" and not envelope:
            # A single JSON array is emitted only after all pages have been collected.
            pending_reports.append(info)
        else:
            write_metadata(info)

    try:
        while True:
            if not (args.capture or neighborhood or args.count_only):
                params["limit"] = min(args.limit, remaining_lines)
                if remaining >= 4096:
                    params["max_bytes"] = min(args.max_bytes or 524288, remaining)
            page = request(args.action, params)
            pages += 1
            rows = page.get("records", []) if args.count_only else page["records"]
            returned += len(rows)
            if page.get("matched_count") is not None:
                has_matches = True
                matches += page["matched_count"]
            for key in ("known_missing_data", "evicted", "persisted_dropped_blocks", "persisted_dropped_bytes"):
                if page.get(key):
                    risks[key] = max(page[key], risks.get(key, page[key]))
            if args.capture and not output and (rows or not neighborhood) and not args.count_only:
                output = open(args.capture, "ab" if args.cursor or args.offset else "wb")
            anchor = None
            if args.action == "context" and page.get("anchor_found"):
                anchor = next((r for r in rows if (r["record_id"] == args.record_id if args.record_id
                               else r["utc_ms"] >= args.utc_ms)), None)
            if envelope:
                # Count the whole JSON envelope, including a longer reason when locally clipped.
                if len(rows) > remaining_lines or len(compact(page).encode("utf-8")) + 1 > remaining:
                    page.update(status="partial", truncated=True,
                                truncated_reason=page.get("truncated_reason") or "local_output_limit")
                remaining -= len(compact(dict(page, records=[])).encode("utf-8")) + 1
            if neighborhood:
                first_visible, stop = visible_window(rows, args, anchor, remaining)
            skipped = 0
            for index, row in enumerate(rows):
                data, next_day = render_row(row, args, day, anchor)
                if output:
                    output.write((compact(row) + "\n").encode("utf-8")
                                 if neighborhood or args.format == "agent" else data)
                size = len(data) - int(args.format == "json" and not collected)
                show = (first_visible <= index < stop if neighborhood
                        else size <= remaining and remaining_lines > 0 and not omitted)
                if show:
                    day = next_day
                    if args.format == "json":
                        collected.append(row)
                    else:
                        sys.stdout.buffer.write(data)
                    remaining -= size
                    remaining_lines -= 1
                else:
                    skipped += 1
                    omitted += 1
                    if not output:
                        if overflow is None:
                            if overflow_path:
                                overflow = open(overflow_path, "xb")
                            else:
                                import tempfile
                                fd, overflow_path = tempfile.mkstemp(prefix="serialbridge-overflow-", suffix=".jsonl")
                                overflow = os.fdopen(fd, "wb")
                        overflow.write((compact(row) + "\n").encode("utf-8"))
            if overflow:
                overflow.flush()
            if output:
                output.flush()
            last = page
            cursor = page.get("next_cursor")
            offset = None if args.count_only else page.get("next_offset")
            if args.full and not (envelope or args.count_only):
                report(page, skipped)
            if not cursor and offset is None:
                incomplete = bool(page.get("truncated") or page.get("status") == "partial")
                break
            if args.one_page or (not output and not args.count_only and
                                 (omitted or remaining_lines == 0 or remaining < 4096)):
                incomplete = True
                break
            if page.get("truncated_reason") == "record_too_large" and not rows:
                incomplete = True
                break
            if cursor:
                if cursor == params.get("cursor"):
                    raise RuntimeError("cursor made no progress")
                params.pop("last", None)
                params.pop("anchor", None)
                params.update(cursor=cursor, pagination="cursor", offset=0)
            elif offset <= params.get("offset", 0):
                raise RuntimeError("offset made no progress")
            else:
                # Never slide a relative time window between offset pages.
                if "last" in params:
                    params.pop("last")
                    params.pop("anchor")
                    params.update(start=page["requested_start"], end=page["requested_end"])
                params["offset"] = offset
    except (OSError, http.client.HTTPException, ValueError, RuntimeError, SystemExit):
        if last is not None and not envelope and args.format == "json" and not args.count_only:
            emit_array()
        if last is not None and (not args.full or args.count_only):
            info = dict(status="partial", truncated=True, pages=pages, fetched_records=returned,
                        local_omitted_records=omitted, capture_file=args.capture,
                        overflow_file=overflow_path if overflow else None, **risks)
            for key in ("next_cursor", "next_offset", "requested_start", "requested_end",
                        "effective_start", "effective_end", "order"):
                if last.get(key) is not None:
                    info[key] = last[key]
            if has_matches:
                info["matched_count"] = matches
            if info.get("next_cursor"):
                # A lost response may mean the server already consumed this single-use cursor.
                info["cursor_may_be_invalid"] = True
            write_metadata(info)
        raise
    finally:
        if output:
            output.close()
        if overflow:
            overflow.close()

    if envelope:
        try:
            visible = dict(page, records=collected, returned_count=len(collected)) if omitted else page
            emit(visible, args.max_output_bytes)
        finally:
            # Preserve the overflow path even when the envelope itself exceeds the budget.
            if omitted:
                report(page, omitted)
    else:
        if args.format == "json" and not args.count_only:
            emit_array()
        if not args.full or args.count_only:
            report(page, omitted)
    return 2 if incomplete or omitted else 0


if __name__ == "__main__":
    # 与 stdout.buffer 的 UTF-8 JSONL/文本输出保持一致；不依赖 Windows ANSI 代码页。
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            stream.reconfigure(encoding="utf-8", errors="replace")
    try:
        sys.exit(main())
    except (OSError, http.client.HTTPException, ValueError, RuntimeError) as exc:
        sys.stdout.buffer.flush()
        print(str(exc), file=sys.stderr)
        sys.exit(2)
