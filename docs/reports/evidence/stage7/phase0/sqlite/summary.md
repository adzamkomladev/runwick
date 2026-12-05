| Test | System | Rate/s median | min to max | p50 ms | p99 ms | Load at start | Heavy runs | Per round (rate, inserted/completed) |
|---|---|---|---|---|---|---|---|---|
| bulk | Runwick main | 3250 | 1704 to 3370 |  |  | 4.4 to 21.6 | 4 of 5 | r1 3250 *; r2 3333 *; r3 2829 *; r4 1704 *; r5 3370 |
| bulk | Runwick prototype | 3084 | 1252 to 3525 |  |  | 4.5 to 14.8 | 4 of 5 | r1 2720 *; r2 3525 *; r3 3084 *; r4 1252 *; r5 3193 |
| drain-w1 | Runwick main | 145 | 124 to 172 |  |  | 4.2 to 19.7 | 4 of 5 | r1 124 *; r2 145 *; r3 153 *; r4 145 *; r5 172 |
| drain-w1 | Runwick prototype | 145 | 97.8 to 156 |  |  | 3.8 to 21.3 | 3 of 5 | r1 121 *; r2 149 *; r3 145; r4 97.8 *; r5 156 |
| drain-w16 | Runwick main | 903 | 466 to 1007 |  |  | 7.1 to 20.5 | 4 of 5 | r1 903 *; r2 1007 *; r3 526 *; r4 466; r5 950 * |
| drain-w16 | Runwick prototype | 712 | 590 to 856 |  |  | 6.1 to 18.1 | 3 of 5 | r1 830 *; r2 590 *; r3 712 *; r4 662; r5 856 |
| enqueue-c1 | Runwick main | 221 | 186 to 260 | 3.4 | 16.4 | 7.2 to 15.9 | 3 of 5 | r1 260 *; r2 219; r3 221 *; r4 186; r5 254 * |
| enqueue-c1 | Runwick prototype | 239 | 152 to 247 | 3.4 | 15.5 | 6.5 to 13.6 | 4 of 5 | r1 245 *; r2 247 *; r3 192 *; r4 152; r5 239 * |
| enqueue-c16 | Runwick main | 776 | 534 to 996 | 16.3 | 89.2 | 7.4 to 11.7 | 4 of 5 | r1 776 *; r2 555 *; r3 534 *; r4 920; r5 996 * |
| enqueue-c16 | Runwick prototype | 714 | 611 to 1015 | 18.7 | 71.7 | 7.7 to 18.1 | 4 of 5 | r1 664 *; r2 611 *; r3 714 *; r4 786; r5 1015 * |

Rate is inserts/s for enqueue tests and completions/s otherwise. Latency is per insert call for enqueue and insert-to-finish for steady. * = heavy load at start (1-minute load average above core count).
