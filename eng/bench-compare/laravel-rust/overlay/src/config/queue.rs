use laravel::config::queue::{Queue, RedisQueue};
use laravel::config::{self, Env};
use laravel::prelude::*;

// The documented Redis tuning (queues.md, "Blocking"): an idle worker blocks on Redis instead of sleeping 3 s between polls.
#[config::section]
fn queue(env: &Env) -> Queue {
    let mut queue = Queue::from_env(env);
    queue.add_connection("redis", RedisQueue::from_env(env).block_for(5.seconds()));
    queue
}
