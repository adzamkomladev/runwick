| Test | System | Rate/s median | min to max | p50 ms | p99 ms | Store CPU ms/job (window) | Load at start | Heavy runs | Per round (rate, inserted/completed) |
|---|---|---|---|---|---|---|---|---|---|
| bulk | Runwick main | 3360 | 3171 to 3826 |  |  | 0.145 | 2.7 to 7.4 | 0 of 5 | r1 3570; r2 3360; r3 3209; r4 3171; r5 3826 |
| bulk | Runwick prototype | 3422 | 3008 to 3700 |  |  | 0.140 | 2.6 to 7.1 | 0 of 5 | r1 3422; r2 3008; r3 3515; r4 3263; r5 3700 |
| drain-w1 | Runwick main | 96.7 | 86.9 to 102 |  |  | 3.063 | 2.7 to 6.7 | 0 of 5 | r1 90.7; r2 96.7; r3 102; r4 86.9; r5 99.0 |
| drain-w1 | Runwick prototype | 88.7 | 78.1 to 105 |  |  | 3.096 | 3.0 to 7.6 | 0 of 5 | r1 94.1; r2 105; r3 78.1; r4 80.2; r5 88.7 |
| drain-w16 | Runwick main | 603 | 458 to 695 |  |  | 0.850 | 2.4 to 16.9 | 1 of 5 | r1 603 *; r2 667; r3 695; r4 458; r5 498 |
| drain-w16 | Runwick prototype | 646 | 512 to 776 |  |  | 0.758 | 2.9 to 10.8 | 1 of 5 | r1 589 *; r2 512; r3 776; r4 692; r5 646 |
| enqueue-c1 | Runwick main | 177 | 62.0 to 230 | 4.6 | 23.4 | 1.650 | 2.9 to 17.6 | 1 of 5 | r1 62.0 *; r2 177; r3 230; r4 175; r5 200 |
| enqueue-c1 | Runwick prototype | 177 | 142 to 239 | 4.7 | 19.0 | 1.400 | 2.6 to 21.6 | 1 of 5 | r1 142 *; r2 164; r3 239; r4 177; r5 192 |
| enqueue-c16 | Runwick main | 1198 | 950 to 1535 | 11.4 | 41.0 | 0.482 | 2.4 to 19.1 | 1 of 5 | r1 950 *; r2 1246; r3 1535; r4 984; r5 1198 |
| enqueue-c16 | Runwick prototype | 1272 | 849 to 1532 | 10.7 | 37.8 | 0.537 | 2.3 to 18.0 | 1 of 5 | r1 849 *; r2 1321; r3 1532; r4 1272; r5 1079 |

Rate is inserts/s for enqueue tests and completions/s otherwise. Latency is per insert call for enqueue and insert-to-finish for steady. * = heavy load at start (1-minute load average above core count).
