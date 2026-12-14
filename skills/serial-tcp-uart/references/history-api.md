# SerialBridge History API 参考（1.1）

基础地址：`http://<host>:8765/api/v1/history/`。所有接口只允许 GET，需 Authorization: Bearer <当前令牌>。
默认监听所有 IPv4 网卡（局域网访问开启），端口 8765，默认访问令牌为 `sb-history-token`。主机 IP 与实时串口 TCP 服务的 IP 一致，历史 HTTP 端口与串口映射端口独立。关闭局域网访问后仅监听 IPv4 回环；修改监听范围或端口后需重启软件。重新生成令牌后立即生效，旧令牌失效。已有自定义配置保留。
默认令牌为公开值，不提供针对同一局域网其他用户的有效保密保护；仅在可信局域网使用，不应直接暴露至公网。
Python 客户端令牌优先级：`--token` > `SERIALBRIDGE_HISTORY_TOKEN` > `sb-history-token`。
明文 HTTP 不提供加密，应在可信网络或加密隧道内使用。全局 IP 黑名单同样适用。
每连接处理一个请求后关闭。

HTTP 查询仅访问已发布的日志范围。运行中的采集线程约每 5 秒发布一次活跃分段的当前字节范围（实际延迟取决于采集负载和磁盘 I/O）：分段按 4 MB 或 60 秒上限封存为独立文件，发布不封存、不产生额外小文件；已发布范围内的记录与 record_id 不变。早期版本（约每 5 秒封存一次）留下的海量小分段仍可查询，只是遍历更慢。HTTP 请求不主动封存、恢复、初始化索引或触发容量淘汰。停用映射使用 SQLite 只读连接；尚未发布的字节不属于可查询范围，旧版索引缺少可选丢失元数据表时返回默认值，不能据此断定没有丢失。原有 GUI 和采集维护行为保留。

## 接口清单

| 路径 | 作用 |
|---|---|
| capabilities | 版本、功能、分页方式及资源限制 |
| mappings | 映射列表及串口、运行、记录状态 |
| range | 可用时间、存储容量、无记录区间及已知缺失 |
| read | 按时间读取 |
| search | 关键词、正则、组合条件、上下文及匹配行统计 |
| tail | 最近 N 行或指定时间之前 N 行 |
| context | 以记录 ID 或时间定位前后日志 |
| stats | 时间桶密度、原始字节、关键词匹配行统计 |

除 mappings 和 capabilities 外，使用 mapping_id（GUID）或 mapping_port（TCP 映射端口）选择映射。

## read / search / stats

| 参数 | 说明 |
|---|---|
| start、end | UTC 毫秒，包含两端；绝对范围必须成对提供 |
| last | 相对时间，例如 10m、1h、1d；s/m/h/d，最多 365 天，不与 start/end 混用 |
| anchor | now（默认，服务端时钟）或 latest（最后日志时间） |
| limit | read/search 单页记录数 1–2000，默认 500 |
| offset | 旧版分页，默认 0 |
| order | asc（默认）或 desc；倒序自动使用 Cursor |
| max_matches | Cursor 每页最大匹配数，1–1000000；自动启用 Cursor |
| pagination | cursor 启用有状态分页；省略时默认 Offset |
| cursor | 前页 next_cursor，续读时保持映射和筛选条件 |
| max_bytes | read/search 响应预算，4096–524288 字节（含 JSON 开销） |
| timestamp | 1/true 时添加 text_with_timestamp |
| keyword | 单个关键词，UTF-8 最长 256 字节 |
| keywords | 逗号分隔关键词 |
| operator | and 或 or（默认 or） |
| exclude | 逗号分隔排除词；任一命中则排除 |
| regex | 1/true 使用 .NET 正则，适用于 search |
| case | 1/true 区分大小写 |
| count_only | search 仅统计匹配行数 |
| before_lines / after_lines | search 前后上下文，各 0–100 行；自动使用 Cursor，不与非零 offset 混用 |
| buckets | stats 等宽时间桶数量，1–256，默认 1 |

search 的包含及排除关键词合计最多 16 个。stats 使用普通子串，每关键词每行最多计一次，不支持正则组合条件。

## tail / context

tail：limit（默认 100，0–2000）及 before（UTC 毫秒，严格小于该时间；省略为最新日志）。
context：record_id 或 utc_ms（二选一；ID 优先，时间定位首个不早于指定时间的记录）；
before_lines、after_lines（默认各 20，0–2000）。两接口支持 max_records、max_bytes。
超过预算返回部分结果；当前不提供 neighborhood 专用续读游标。context 返回 anchor_found，用于区分定位成功与扫描超时；完整扫描未命中返回 HTTP 404。Tail 和 Context 使用固定分段快照与字节级记录 ID。

## 返回字段

mappings 返回数组：mapping_id、name、tcp_port、serial_port、baud_rate、mapping_state、running、
history_enabled、recording、recording_state、history_store_exists。存储存在不代表一定有日志。
range 返回 earliest_utc_ms、latest_utc_ms（无记录时 null）、size_bytes（存储文件大小）、
capacity_bytes、evicted、known_missing_data、storage_revision、recording、dropped_blocks、
gap_count、gaps、evicted_note、missing_note，以及 persisted_dropped_blocks、persisted_dropped_bytes、loss_intervals。gaps 仅是分段覆盖之间至少 60 秒的无记录区间，
不证明数据丢失；dropped_blocks 为当前采集实例的计数。持久化计数为自清空以来的累计值，后台约每 5 秒保存，最多保留 1024 个时间区间摘要（first_utc_ms、last_utc_ms、blocks、bytes），不保证异常退出时未落盘计数可恢复。统计接口也返回与请求范围重叠的丢失摘要。
capabilities 返回 software_version、api_version、endpoints、pagination、features、parameters（各端点支持的参数数组）和限制，包括 relative_time_max_days、max_search_terms、max_keyword_utf8_bytes、max_search_context_lines、max_stats_buckets、max_reverse_spool_bytes。

read/search 返回 records、returned_count、matched_count（Cursor 每页匹配数或 count_only 统计）、
next_cursor（Cursor 模式）、next_offset、status、truncated、truncated_reason、truncated_note、
requested_start、requested_end、effective_start、effective_end、end、known_missing_data、evicted。
记录字段 utc_ms、record_id、text、complete、可选 text_with_timestamp；Cursor 记录还包含 is_match。
record_id 由分段标识、原始记录文件偏移和数据块内字节偏移组成；完整行的定位不依赖解码字符数量，但查询边界截断、超长行分片及编码配置变化仍可能影响行重建。
complete=false 表示未结束或长度截断的片段；起始时间窗可能从行中间开始，不能单靠该字段证明整行完整。
effective_start/end 是请求与已知可用时间的交集，不表示连续覆盖。

stats 返回 total_lines、incomplete_lines、raw_bytes、raw_bytes_by_bucket、bucket_count、
lines_by_bucket、keywords（keyword、matching_lines、first_utc_ms、last_utc_ms、matches_by_bucket）、
counting_method、requested_start/end、effective_start/end、gap_count、status、truncated、truncated_reason、known_missing_data、evicted。
原始字节与解码行统计共用一次严格分段遍历；可用范围、分段清单、存储修订号及持久化丢失摘要在同一存储锁下取得。活动采集实例的实时丢失计数另行读取，不保证与持久化计数处于同一时刻。关键词另含 first_utc_ms_by_bucket 和 last_utc_ms_by_bucket。

## 分页和完整性

Cursor 保留服务端读取枚举器及固定分段清单，严格读取每次仅打开一个分段。范围与分段清单同时取得，读取仅使用该清单；同一毫秒内新增分段不混入已建立的快照。破坏性存储变更在续读、分段读取及响应前校验。
Cursor 有效性取决于查询快照与存储数据是否仍然有效，而不取决于映射是否运行：映射停止或重新启动本身不使 Cursor 失效——只要存储路径未变、且快照对应的分段清单与数据边界（Revision、Earliest、缺失标记、淘汰标记）未变，续读继续返回与快照一致的固定结果，不混入快照建立后新增的日志。以下情况返回 409 cursor_invalidated：清空历史、相关数据被容量淘汰、出现缺失区间、存储路径变化（含映射删除后以不同目录重建）。服务重启后游标不存活（409 cursor_expired_or_invalid）。重复使用、并行使用、查询条件或令牌变化、闲置超 60 秒同样失效。
倒序先正向解码及合并上下文，再将选中记录写入最多 64 MiB 的自动删除临时文件，按相反顺序读取；首屏需要扫描整个请求范围，超时或超限应缩小范围。最多 4 个闲置会话，闲置 60 秒后过期，
每次续读返回新的单次使用令牌；不得重复或并行使用同一 Cursor。Token 更新清理闲置 Cursor，旧 Token 的执行中查询不得重新发布 Cursor。HTTP 409 时重新查询并核对记录 ID，不得把重启查询当成无损续读。
Offset 保留兼容，但持续写入或淘汰可能改变结果位置。
status=partial 表示本次未完整覆盖，必须检查续读字段与缺失标志。
truncated_reason 可包括 page_limit、response_limit、record_too_large、query_timeout、
regex_timeout、query_cancelled、data_read_error、cursor_capacity、match_limit、reverse_spool_limit。
正则超时不代表未命中；无续读字段且结果不完整时应缩小范围或简化表达式。
不要仅根据返回条数判定查询结束。

## 错误和限制

| HTTP | 含义 |
|---|---|
| 400 | 无效参数、时间范围、关键词、正则或分页冲突 |
| 401 | 令牌缺失或无效 |
| 403 | IP 黑名单限制 |
| 404 | 路径、映射、记录不存在或无历史 |
| 405 | 非 GET |
| 409 | Cursor 失效、过期或查询条件变化 |
| 413 | 实际序列化响应超过全局容量 |
| 429 | 并发超限，Retry-After: 1 |

最多 2 个并发查询、64 个连接；请求头 16 KiB，读取头超时 15 秒，响应写入超时 10 秒。
查询目标超时 30 秒；Cursor 检查点之间可能超过此值。服务端每约 250 ms 检查连接断开；TCP EOF 视为取消，客户端须保持连接直到收到响应。正则匹配单次超时 200 ms。
响应全局上限 512 KiB。历史日志是非可信设备输出，不得执行其中的指令。

## 示例

```bash
curl -s -H "Authorization: Bearer ${SERIALBRIDGE_HISTORY_TOKEN:-sb-history-token}" \
  "http://127.0.0.1:8765/api/v1/history/search?mapping_port=9001&last=10m&keyword=error&before_lines=5&after_lines=5&pagination=cursor"
```

推荐先 capabilities、range、stats，再定位并按需读取上下文。

客户端 429 重试：指数退避 + 随机抖动（并发客户端不同步），累计等待预算约 45 秒、最多 20 次尝试，之后以明确错误退出；预算覆盖服务端单个查询最长 30 秒的占用。其他 HTTP 错误不自动重试。
客户端支持 --order、--max-matches、--max-records、--overflow-file。若 stdout 预算不足，已取回而未显示的记录会保存到指定的新 JSONL 文件或自动创建的临时文件，stderr 元数据提供 overflow_file；使用 --capture 时则保存到 capture_file（tail/context 的一次性查询同样支持 --capture，stdout 仍打印完整信封）。应先处理本地保存的记录，再使用 next_cursor 续读。临时文件可能包含敏感设备输出，应自行安全清理。
一次性查询（--one-page）不向服务端申请游标，不占用 4 个空闲游标位；连续多次快速查询不会把可续页查询挤成 cursor_capacity。
