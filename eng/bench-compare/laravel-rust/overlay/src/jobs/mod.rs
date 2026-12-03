use laravel::queue::{Queueable, job};
use laravel::redis;

pub fn now_ms() -> i64 {
    std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map_or(0, |d| d.as_millis() as i64)
}

/// The benchmark job: a ~1 KiB payload, an optional CPU load (BENCH_CPU_ITERS rounds of SHA-256 over 1 KiB), and a completion count.
/// `bench:done` counts handler returns; with BENCH_LAT set, `bench:lat` also gets the push-to-return time in ms.
#[derive(Queueable)]
pub struct NoopJob {
    pub pad: String,
    pub pushed_ms: i64,
}

#[job]
impl NoopJob {
    async fn handle(self) -> laravel::Result<()> {
        let iters: usize = std::env::var("BENCH_CPU_ITERS").ok().and_then(|v| v.parse().ok()).unwrap_or(0);
        if iters > 0 {
            laravel::task::spawn_blocking(move || {
                use sha2::{Digest, Sha256};
                let mut b = vec![b'x'; 1024];
                for _ in 0..iters {
                    let d = Sha256::digest(&b);
                    b[..32].copy_from_slice(&d);
                }
            })
            .await?;
        }
        if std::env::var_os("BENCH_LAT").is_some() {
            redis::rpush("bench:lat", (now_ms() - self.pushed_ms).to_string()).await?;
        }
        redis::incr("bench:done", 1).await?;
        Ok(())
    }
}
