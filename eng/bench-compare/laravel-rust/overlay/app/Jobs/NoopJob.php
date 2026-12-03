<?php
namespace App\Jobs;

use Illuminate\Contracts\Queue\ShouldQueue;
use Illuminate\Foundation\Queue\Queueable;
use Illuminate\Support\Facades\Redis;

// The Rust daemon pops a job before it runs and keeps no record of it, so completions are counted by the job itself:
// bench:done is the number of handler returns, bench:lat the push-to-return times in ms (Laravel stamps pushedAt on every payload).
class NoopJob implements ShouldQueue
{
    use Queueable;
    public function __construct(public string $pad) {}
    public function handle(): void
    {
        $n = (int) getenv('BENCH_CPU_ITERS');
        $b = str_repeat('x', 1024);
        for ($i = 0; $i < $n; $i++) { $b = hash('sha256', $b, true) . substr($b, 32); }
        $pushed = $this->job?->payload()['pushedAt'] ?? null;
        if ($pushed !== null && getenv('BENCH_LAT')) { Redis::rpush('bench:lat', round((microtime(true) - (float) $pushed) * 1000, 2)); }
        Redis::incr('bench:done');
    }
}
