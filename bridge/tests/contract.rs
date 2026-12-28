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
        assert_eq!(serde_json::to_value(message).unwrap(), example);
        seen += 1;
    }
    assert!(seen > 0);
}
