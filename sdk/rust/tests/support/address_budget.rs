use super::*;

#[test]
fn pending_dns_does_not_hold_the_call_past_its_deadline() {
    let (release, blocked) = sync_channel::<()>(1);
    let result = resolve_within(Duration::from_millis(25), move || {
        let _ = blocked.recv();
        Ok(Vec::new())
    });
    release.send(()).unwrap();
    assert_eq!(result.unwrap_err().code, TIMEOUT);
}

#[test]
fn ninth_resolver_waits_for_capacity_inside_its_deadline() {
    static TEST_SLOTS: ResolverSlots = ResolverSlots::new();
    let mut held = (0..MAX_RESOLVERS).map(|_| {
        TEST_SLOTS.acquire(Instant::now(), Duration::from_secs(1)).unwrap()
    }).collect::<Vec<_>>();
    let (result_tx, result_rx) = sync_channel(1);
    let resolver = std::thread::spawn(move || {
        result_tx.send(resolve_within_slots(&TEST_SLOTS, Duration::from_secs(2), || {
            Ok(vec!["127.0.0.1:1234".parse().unwrap()])
        })).unwrap();
    });
    assert!(matches!(result_rx.recv_timeout(Duration::from_millis(25)), Err(RecvTimeoutError::Timeout)));
    drop(held.pop());
    assert_eq!(result_rx.recv_timeout(Duration::from_secs(2)).unwrap().unwrap()[0].port(), 1234);
    resolver.join().unwrap();
}

#[test]
fn an_unreachable_first_address_only_gets_its_share_of_the_budget() {
    let first = "[::1]:1234".parse().unwrap();
    let second = "127.0.0.1:1234".parse().unwrap();
    let time_left = std::cell::Cell::new(Duration::from_millis(100));
    let result = try_resolved(vec![first, second], || time_left.get(), |address, slice| {
        assert_eq!(slice, Duration::from_millis(50));
        if address == first {
            time_left.set(time_left.get() - slice);
            return Err(io::Error::from(io::ErrorKind::TimedOut));
        }
        Ok(address)
    }, classify);
    assert_eq!(result.unwrap(), second);
}
