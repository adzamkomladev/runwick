| Test | System | Rate/s median | min to max | p50 ms | p99 ms | Store CPU ms/job (window) | Load at start | Heavy runs | Per round (rate, inserted/completed) |
|---|---|---|---|---|---|---|---|---|---|
| bulk | Runwick main | 2888 | 2457 to 3431 |  |  | 0.185 | 4.4 to 5.5 | 0 of 5 | r1 2837; r2 3277; r3 2457; r4 3431; r5 2888 |
| bulk | Runwick prototype | 3252 | 2749 to 3467 |  |  | 0.156 | 4.2 to 5.4 | 0 of 5 | r1 3252; r2 2749; r3 2961; r4 3363; r5 3467 |
| drain-w1 | Runwick main | 94.7 | 77.7 to 122 |  |  | 8.583 | 3.5 to 5.0 | 0 of 5 | r1 78.3; r2 77.7; r3 94.7; r4 110; r5 122 |
| drain-w1 | Runwick prototype | 93.8 | 76.0 to 138 |  |  | 8.693 | 2.8 to 4.8 | 0 of 5 | r1 76.0; r2 93.8; r3 104; r4 93.0; r5 138 |
| drain-w16 | Runwick main | 597 | 489 to 639 |  |  | 1.861 | 6.4 to 9.7 | 2 of 5 | r1 639 *; r2 489; r3 490; r4 615; r5 597 * |
| drain-w16 | Runwick prototype | 616 | 532 to 654 |  |  | 1.784 | 5.3 to 9.2 | 2 of 5 | r1 561; r2 654 *; r3 532; r4 616 *; r5 643 |
| enqueue-c1 | Runwick main | 121 | 112 to 150 | 6.6 | 37.0 | 4.748 | 3.6 to 7.7 | 0 of 5 | r1 112; r2 122; r3 113; r4 150; r5 121 |
| enqueue-c1 | Runwick prototype | 127 | 100 to 157 | 6.1 | 29.5 | 4.425 | 3.4 to 6.5 | 0 of 5 | r1 127; r2 100; r3 113; r4 157; r5 138 |
| enqueue-c16 | Runwick main | 714 | 681 to 911 | 15.5 | 106 | 4.430 | 3.1 to 8.2 | 1 of 5 | r1 853; r2 695 *; r3 681; r4 714; r5 911 |
| enqueue-c16 | Runwick prototype | 765 | 609 to 806 | 14.8 | 109 | 4.311 | 3.7 to 6.6 | 0 of 5 | r1 767; r2 682; r3 765; r4 806; r5 609 |

Rate is inserts/s for enqueue tests and completions/s otherwise. Latency is per insert call for enqueue and insert-to-finish for steady. * = heavy load at start (1-minute load average above core count).
