use std::io::{self, BufRead};

use remote_control_opaque_server::handle;

fn main() {
    let stdin = io::stdin();
    for line in stdin.lock().lines() {
        let response = match line {
            Ok(line) => handle(&line),
            Err(_) => {
                eprintln!("Failed to read OPAQUE request.");
                break;
            }
        };
        match response {
            Ok(json) => println!("{json}"),
            Err(_) => println!(r#"{{"error":"OPAQUE operation failed"}}"#),
        }
    }
}
