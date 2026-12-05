| Test | System | Rate/s median | min to max | p50 ms | p99 ms | Load at start | Heavy runs | Per round (rate, inserted/completed) |
|---|---|---|---|---|---|---|---|---|
| bulk | Runwick main | 2391 | 2391 to 2391 |  |  | 5.7 to 5.7 | 0 of 1 | r1 2391 |
| bulk | Runwick prototype | 3129 | 3129 to 3129 |  |  | 5.7 to 5.7 | 0 of 1 | r1 3129 |
| drain-w1 | Runwick main | 191 | 191 to 191 |  |  | 5.4 to 5.4 | 0 of 1 | r1 191 |
| drain-w1 | Runwick prototype | 217 | 217 to 217 |  |  | 4.8 to 4.8 | 0 of 1 | r1 217 |
| enqueue-c1 | Runwick main | 210 | 210 to 210 | 3.9 | 17.2 | 4.3 to 4.3 | 0 of 1 | r1 210 |
| enqueue-c1 | Runwick prototype | 174 | 174 to 174 | 4.6 | 20.0 | 4.6 to 4.6 | 0 of 1 | r1 174 |

Rate is inserts/s for enqueue tests and completions/s otherwise. Latency is per insert call for enqueue and insert-to-finish for steady. * = heavy load at start (1-minute load average above core count).
