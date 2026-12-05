| Test | System | Rate/s median | min to max | p50 ms | p99 ms | Store CPU ms/job (window) | Load at start | Heavy runs | Per round (rate, inserted/completed) |
|---|---|---|---|---|---|---|---|---|---|
| bulk | Runwick main | 2615 | 2072 to 3341 |  |  | 0.187 | 6.2 to 18.6 | 3 of 5 | r1 3341 *; r2 2615; r3 2149 *; r4 3298; r5 2072 * |
| bulk | Runwick prototype | 2825 | 2300 to 3488 |  |  | 0.180 | 6.8 to 20.0 | 2 of 5 | r1 3488 *; r2 2300; r3 2825 *; r4 3117; r5 2425 |
| drain-w1 | Runwick main | 85.8 | 68.4 to 129 |  |  | 7.902 | 5.3 to 18.4 | 2 of 5 | r1 129 *; r2 85.8; r3 68.4 *; r4 112; r5 82.5 |
| drain-w1 | Runwick prototype | 104 | 60.0 to 114 |  |  | 7.283 | 5.9 to 21.5 | 1 of 5 | r1 110; r2 104; r3 93.0 *; r4 114; r5 60.0 |
| drain-w16 | Runwick main | 663 | 417 to 692 |  |  | 1.567 | 8.4 to 20.1 | 5 of 5 | r1 511 *; r2 682 *; r3 663 *; r4 692 *; r5 417 * |
| drain-w16 | Runwick prototype | 603 | 492 to 758 |  |  | 1.859 | 8.6 to 16.3 | 5 of 5 | r1 603 *; r2 603 *; r3 492 *; r4 758 *; r5 528 * |
| enqueue-c1 | Runwick main | 118 | 98.2 to 139 | 7.0 | 26.5 | 4.189 | 6.2 to 30.1 | 3 of 5 | r1 98.2 *; r2 102; r3 118 *; r4 137 *; r5 139 |
| enqueue-c1 | Runwick prototype | 130 | 83.6 to 142 | 6.2 | 28.5 | 4.376 | 5.9 to 27.1 | 3 of 5 | r1 119 *; r2 142; r3 131 *; r4 130 *; r5 83.6 |
| enqueue-c16 | Runwick main | 762 | 490 to 897 | 16.4 | 81.8 | 3.612 | 5.3 to 22.2 | 4 of 5 | r1 762 *; r2 812 *; r3 897 *; r4 674 *; r5 490 |
| enqueue-c16 | Runwick prototype | 848 | 653 to 935 | 14.9 | 58.6 | 3.326 | 6.6 to 21.1 | 4 of 5 | r1 916 *; r2 848; r3 935 *; r4 753 *; r5 653 * |

Rate is inserts/s for enqueue tests and completions/s otherwise. Latency is per insert call for enqueue and insert-to-finish for steady. * = heavy load at start (1-minute load average above core count).
