use melvor_bridge::Message;
use serde_json::Value;

#[test]
fn every_example_is_a_message_and_back() {
    let folder = concat!(env!("CARGO_MANIFEST_DIR"), "/../contract/examples");
    let mut seen = 0;
    for entry in std::fs::read_dir(folder).unwrap() {
        let path = entry.unwrap().path();
        let text = std::fs::read_to_string(&path).unwrap();
        let example: Value = serde_json::from_str(&text).unwrap();
        let message: Message = serde_json::from_value(example.clone())
            .unwrap_or_else(|e| panic!("{}: {e}", path.display()));
        // Not `assert_eq!`: its failure would print the token.
        assert!(
            serde_json::to_value(message).unwrap() == example,
            "{}: not the same after a round trip",
            path.display()
        );
        seen += 1;
    }
    assert!(seen > 0);
}

#[test]
fn the_token_is_not_in_debug_output() {
    let path = concat!(
        env!("CARGO_MANIFEST_DIR"),
        "/../contract/examples/hello.json"
    );
    let message: Message = serde_json::from_str(&std::fs::read_to_string(path).unwrap()).unwrap();
    let debug = format!("{message:?}");
    assert!(debug.contains("Token(hidden)"));
    assert!(!debug.contains("example-token-not-real"));
}
