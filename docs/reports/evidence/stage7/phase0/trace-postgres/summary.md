| Test | System | Rate/s median | min to max | p50 ms | p99 ms | Store CPU ms/job (window) | Load at start | Heavy runs | Per round (rate, inserted/completed) |
|---|---|---|---|---|---|---|---|---|---|
| bulk | Runwick main | 1875 | 1875 to 1875 |  |  | 0.288 | 6.1 to 6.1 | 0 of 1 | r1 1875 |
| bulk | Runwick prototype | 2733 | 2733 to 2733 |  |  | 0.202 | 5.8 to 5.8 | 0 of 1 | r1 2733 |
| drain-w1 | Runwick main | 104 | 104 to 104 |  |  | 7.867 | 4.9 to 4.9 | 0 of 1 | r1 104 |
| drain-w1 | Runwick prototype | 96.1 | 96.1 to 96.1 |  |  | 8.614 | 4.6 to 4.6 | 0 of 1 | r1 96.1 |
| enqueue-c1 | Runwick main | 147 | 147 to 147 | 5.9 | 20.0 | 3.942 | 8.9 to 8.9 | 1 of 1 | r1 147 * |
| enqueue-c1 | Runwick prototype | 157 | 157 to 157 | 5.5 | 16.8 | 3.685 | 7.5 to 7.5 | 0 of 1 | r1 157 |

Rate is inserts/s for enqueue tests and completions/s otherwise. Latency is per insert call for enqueue and insert-to-finish for steady. * = heavy load at start (1-minute load average above core count).
