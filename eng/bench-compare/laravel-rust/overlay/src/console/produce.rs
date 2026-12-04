use laravel::console::{Console, command};
use laravel::queue;

use crate::jobs::{NoopJob, now_ms};

fn job(pad: &str) -> NoopJob {
    NoopJob { pad: pad.to_string(), pushed_ms: now_ms() }
}

/// Benchmark producer: single dispatches on --calls concurrent tasks, bulk chunks of 1000, or a paced stream (--rate for --seconds). Prints one JSON line.
#[command("bench:produce")]
pub async fn produce(
    #[arg(long, default_value_t = 1000)] n: usize,
    #[arg(long, default_value = "single")] mode: String,
    #[arg(long, default_value_t = 1)] calls: usize,
    #[arg(long, default_value_t = 0.0)] rate: f64,
    #[arg(long, default_value_t = 0.0)] seconds: f64,
    #[arg(long, default_value_t = 1000)] chunk: usize,
    console: &mut Console,
) -> laravel::Result<()> {
    let pad = "x".repeat(1024 - 16);
    laravel::redis::incr("bench:warm", 1).await?; // open the Redis connection before the clock starts
    let t0 = std::time::Instant::now();
    let start = now_ms();
    let mut lat: Vec<f64> = Vec::new();
    let mut sent = 0usize;
    if mode == "bulk" {
        sent = 0;
        while sent < n {
            let k = chunk.min(n - sent);
            queue::bulk((0..k).map(|_| job(&pad)).collect::<Vec<_>>()).await?;
            sent += k;
        }
    } else if rate > 0.0 {
        sent = 0;
        let every = std::time::Duration::from_secs_f64(1.0 / rate);
        let mut next = std::time::Instant::now();
        while t0.elapsed().as_secs_f64() < seconds {
            job(&pad).dispatch().await?;
            sent += 1;
            next += every;
            if let Some(w) = next.checked_duration_since(std::time::Instant::now()) {
                laravel::task::sleep(w).await;
            }
        }
    } else {
        sent = 0;
        let calls = calls.max(1);
        let tasks: Vec<_> = (0..calls)
            .map(|i| {
                let per = n / calls + usize::from(i < n % calls); // the remainder goes to the first tasks
                let pad = pad.clone();
                laravel::task::spawn(async move {
                    let mut l = Vec::with_capacity(per);
                    for _ in 0..per {
                        let t = std::time::Instant::now();
                        job(&pad).dispatch().await?;
                        l.push(t.elapsed().as_secs_f64() * 1000.0);
                    }
                    Ok::<Vec<f64>, laravel::Error>(l)
                })
            })
            .collect::<Vec<_>>();
        for t in tasks {
            let l = t.await??;
            sent += l.len();
            lat.extend(l);
        }
    }
    let end = start + t0.elapsed().as_millis() as i64;
    console.line(format!("{{\"start\":{},\"end\":{},\"n\":{},\"lat\":{:?}}}", start as f64 / 1000.0, (end as f64).max(start as f64 + 1.0) / 1000.0, sent, lat));
    Ok(())
}
