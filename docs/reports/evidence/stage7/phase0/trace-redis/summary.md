| Test | System | Rate/s median | min to max | p50 ms | p99 ms | Store CPU ms/job (window) | Load at start | Heavy runs | Per round (rate, inserted/completed) |
|---|---|---|---|---|---|---|---|---|---|
| bulk | Runwick main | 3951 | 3951 to 3951 |  |  | 0.136 | 4.4 to 4.4 | 0 of 1 | r1 3951 |
| bulk | Runwick prototype | 3724 | 3724 to 3724 |  |  | 0.138 | 4.5 to 4.5 | 0 of 1 | r1 3724 |
| drain-w1 | Runwick main | 106 | 106 to 106 |  |  | 2.872 | 4.2 to 4.2 | 0 of 1 | r1 106 |
| drain-w1 | Runwick prototype | 90.8 | 90.8 to 90.8 |  |  | 3.397 | 3.8 to 3.8 | 0 of 1 | r1 90.8 |
| enqueue-c1 | Runwick main | 254 | 254 to 254 | 3.6 | 8.5 | 1.176 | 4.3 to 4.3 | 0 of 1 | r1 254 |
| enqueue-c1 | Runwick prototype | 218 | 218 to 218 | 3.8 | 14.7 | 1.418 | 4.2 to 4.2 | 0 of 1 | r1 218 |

Rate is inserts/s for enqueue tests and completions/s otherwise. Latency is per insert call for enqueue and insert-to-finish for steady. * = heavy load at start (1-minute load average above core count).
