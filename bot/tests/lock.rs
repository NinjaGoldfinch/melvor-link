//! Every package but the two of this repository comes from crates.io, with a checksum.

#[test]
fn every_package_is_from_the_registry() {
    let root = concat!(env!("CARGO_MANIFEST_DIR"), "/..");
    let lock = std::fs::read_to_string(format!("{root}/Cargo.lock")).unwrap();
    let mut ours = 0;
    for package in lock.split("[[package]]").skip(1) {
        let name = package.lines().find(|line| line.starts_with("name = "));
        if matches!(
            name,
            Some("name = \"melvor-bot\"" | "name = \"melvor-bridge\"")
        ) {
            ours += 1;
            continue;
        }
        let registry = "source = \"registry+https://github.com/rust-lang/crates.io-index\"";
        assert!(package.lines().any(|line| line == registry), "{package}");
        assert!(
            package.lines().any(|line| line.starts_with("checksum = ")),
            "{package}"
        );
    }
    assert_eq!(ours, 2);
    let manifest = std::fs::read_to_string(format!("{root}/Cargo.toml")).unwrap();
    assert!(!manifest.contains("[patch") && !manifest.contains("[replace"));
}
