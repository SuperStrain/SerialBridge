# SerialBridge History API 参考

只读 HTTP 接口，供需要绕过 `serial_history.py` 自己发请求时查阅。日常查询优先用脚本，
它已经处理了分页、时间范围和输出格式。

- 基础地址：`http://<SerialBridge 主机>:<端口>/api/v1/history/`，端口默认 8765。
- 每个请求都要带 `Authorization: Bearer <令牌>`；只允许 `GET`，其他方法（包括 `HEAD`）
  一律 `405`。
- 明文 HTTP/1.1，每个响应之后关闭连接，不支持 keep-alive，一条连接只处理一个请求。

## 接口

| 路径 | 参数 | 用途 |
|---|---|---|
| `mappings` | 无 | 列出所有映射，包括未运行的 |
| `range` | 映射参数 | 可用的时间范围与记录状态 |
| `read` | 映射参数 + 时间 + 分页 | 按时间读取行 |
| `search` | 同 `read`，再加 `keyword` | 按关键词或正则筛选行 |

映射参数：`mapping_port=<TCP 端口>` 或 `mapping_id=<映射 ID>`。`mapping_id` 接受 GUID 的
任意写法；两者都给时 `mapping_id` 优先，它无法解析时回退到 `mapping_port`。参数名不区分
大小写，多余的参数被忽略。

| 参数 | 适用 | 说明 |
|---|---|---|
| `start`、`end` | `read` / `search` | 必填。UTC 毫秒时间戳，两端都包含，`start` 不能大于 `end` |
| `limit` | `read` / `search` | 每页行数，1–2000，默认 500 |
| `offset` | `read` / `search` | 跳过前面多少条匹配的行，默认 0；翻页时用上一页的 `next_offset` |
| `keyword` | `search` | 必填，UTF-8 编码最长 256 字节 |
| `regex` | `search` | 取 `1` 或 `true` 时把 `keyword` 当作 .NET 正则 |
| `case` | `search` | 取 `1` 或 `true` 时区分大小写 |
| `timestamp` | `read` / `search` | 取 `1` 或 `true` 时每条记录附带 `text_with_timestamp` |

```bash
curl -s -H "Authorization: Bearer sb-history-token" \
  "http://192.168.1.100:8765/api/v1/history/read?mapping_port=9001&start=1797000000000&end=1797003600000&limit=2000"
```

## 返回

| 接口 | 字段 |
|---|---|
| `mappings` | JSON 数组，每项 `mapping_id`、`name`、`tcp_port` |
| `range` | `earliest_utc_ms`、`latest_utc_ms`（没有数据时为 `null`）、`size_bytes`、`capacity_bytes`、`evicted`、`evicted_note`、`recording`、`dropped_blocks`、`gap_count`、`gaps`（由 `start_utc_ms`、`end_utc_ms` 组成的数组，只列 60 秒及以上的空隙）、`missing_note` |
| `read` / `search` | `records`（每项 `utc_ms`、`text`，可选 `text_with_timestamp`）、`next_offset`、`truncated`、`truncated_note`、`effective_start`、`end` |

`range` 各字段的含义见 SKILL.md 的“读懂结果”；`evicted_note`、`missing_note`、`truncated_note`
是给人看的中文说明。`read` / `search` 的字段：

| 字段 | 含义 |
|---|---|
| `records` | 本页的行，按时间升序。`utc_ms` 是主机收到这一行第一个字节的时间，`text` 是行文本 |
| `next_offset` | 下一页的 `offset`，等于本次请求的 `offset` 加上本页返回的行数；没有可续读的位置时为 `null` |
| `truncated` | 结果不完整：到了页大小或单次响应上限，或者查询超时。为 `false` 表示这个时间窗的结果已经取完 |
| `effective_start`、`end` | 回显本次请求的 `start`、`end` |

翻页：`truncated` 为 `true` 且 `next_offset` 不为 `null` 时，带上 `offset=<next_offset>`
请求下一页，所以要取第 N 页得先拿到前一页的 `next_offset`。`truncated` 为 `true` 而
`next_offset` 为 `null`，表示查询超时且这一页没有拿到任何记录，继续请求也不会有进展，
需要缩小时间范围。不要用“本页是否正好 `limit` 条”判断还有没有下一页：一页可能被单次
响应上限或查询超时截短。

## 错误码

| 状态码 | `error` | 含义 |
|---|---|---|
| 400 | `invalid_range` | 缺少 `start` 或 `end`、不是整数、`start` 大于 `end`，或超出可表示的时间范围 |
| 400 | `keyword_required` | `search` 没有带 `keyword` |
| 400 | `keyword_too_long` | `keyword` 超过 256 字节 |
| 400 | `invalid_regex` | `regex=1` 时 `keyword` 不是合法的 .NET 正则 |
| 400 | `bad_request` | 请求行格式错误 |
| 401 | `unauthorized` | 缺少令牌或令牌不对 |
| 404 | `not_found` | 路径不存在 |
| 404 | `mapping_not_found` | 映射参数没有对应到任何映射 |
| 405 | `read_only` | 使用了 `GET` 以外的方法 |
| 429 | `too_many_requests` | 已有 2 个查询在执行，稍后重试 |

## 限制

- 同时处理 2 个查询，超出的请求立即得到 `429`；最多同时保持 64 个连接；读取请求头
  限时 15 秒。
- 单次查询 30 秒超时，超时返回已有的部分结果；单次响应里行文本的总量上限 512 KB，
  超出时截断并给出 `next_offset`。
- 正则逐行匹配，每行最长 200 ms，超时的行视为不匹配。
- 只监听 IPv4；软件的 IP 黑名单不作用于这个接口，访问控制只靠令牌。
- 端口被占用等原因导致服务没有启动时，软件只在应用日志里记一条警告，“设置”页照常
  显示地址，连接则被拒绝。
