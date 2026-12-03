# Transactional run (Stage 6, step 4)

`run.sh`: on PostgreSQL, 50 times a second an application row and its job are committed in one source transaction through the outbox,
next to 100 jobs/s of ordinary load, with two worker kills (and 5% of producer replies dropped). `results/check.json` holds the end counts:
3991 application rows = 3991 outbox messages, all delivered, all 3991 jobs succeeded; 5 outbox jobs have a store execution count above one. The query does not say why (the count can advance before a handler runs),
so this is not proof they were kills' reruns. One run, and the totals can differ by a few offers because the kill snapshot is taken while offers continue.
