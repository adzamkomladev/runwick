\set n random(1, 20000)
\set s random(1, 9000000000000)
SELECT runwick.ckpt(runwick.u(:n), md5((:s)::text));
