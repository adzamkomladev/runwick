| Test | System | Rate/s median | min to max | p50 ms | p99 ms | Store CPU ms/job (window) | Load at start | Heavy runs | Per round (rate, inserted/completed) |
|---|---|---|---|---|---|---|---|---|---|
| bulk | Runwick main | 2347 | 2347 to 2347 |  |  | 0.185 | 15.7 to 15.7 | 1 of 1 | r1 2347 * |
| bulk | Runwick prototype | 2079 | 2079 to 2079 |  |  | 0.180 | 16.0 to 16.0 | 1 of 1 | r1 2079 * |
| drain-w1 | Runwick main | 83.9 | 83.9 to 83.9 |  |  | 7.181 | 18.5 to 18.5 | 1 of 1 | r1 83.9 * |
| drain-w1 | Runwick prototype | 84.2 | 84.2 to 84.2 |  |  | 7.544 | 17.6 to 17.6 | 1 of 1 | r1 84.2 * |
| enqueue-c1 | Runwick main | 109 | 109 to 109 | 7.6 | 33.0 | 3.707 | 10.7 to 10.7 | 1 of 1 | r1 109 * |
| enqueue-c1 | Runwick prototype | 130 | 130 to 130 | 6.4 | 24.7 | 3.701 | 17.4 to 17.4 | 1 of 1 | r1 130 * |

Rate is inserts/s for enqueue tests and completions/s otherwise. Latency is per insert call for enqueue and insert-to-finish for steady. * = heavy load at start (1-minute load average above core count).
