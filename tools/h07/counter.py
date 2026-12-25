"""Synthetic event model only. One instance per new single-peer check."""
from dataclasses import dataclass

@dataclass
class HandshakeCounts:
    timer_fired: int = 0
    initial_accepted: int = 0
    retry_accepted: int = 0
    send_errors: int = 0
    first_accept_us: int | None = None
    last_retry_us: int | None = None

    def on_timer(self):
        self.timer_fired += 1

    def on_initiation_batch(self, *, is_retry: bool, accepted: bool, elapsed_us: int):
        # Only from the engine after its initiation-specific SendBuffers call.
        if not accepted:
            self.send_errors += 1
            return
        if self.first_accept_us is None:
            self.first_accept_us = elapsed_us
        if is_retry:
            self.retry_accepted += 1
            self.last_retry_us = elapsed_us
        else:
            self.initial_accepted += 1

if __name__ == '__main__':
    a=HandshakeCounts()
    a.on_initiation_batch(is_retry=False,accepted=True,elapsed_us=1)
    assert a.initial_accepted==1 and a.retry_accepted==0
    a.on_timer()  # early exit before sending
    assert a.timer_fired==1 and a.retry_accepted==0
    a.on_initiation_batch(is_retry=True,accepted=False,elapsed_us=5_200_000)
    assert a.send_errors==1 and a.retry_accepted==0
    a.on_timer()
    a.on_initiation_batch(is_retry=True,accepted=True,elapsed_us=10_500_000)
    assert a.retry_accepted==1 and a.last_retry_us==10_500_000
    assert HandshakeCounts().first_accept_us is None
    print('5/5 synthetic assertions passed')
