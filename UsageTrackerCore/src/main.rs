use shiji_core::stats::Engine;
use std::collections::HashMap;
use std::path::PathBuf;
use std::sync::{Arc, Mutex};
use tiny_http::{Header, Method, Response, Server, StatusCode};

fn main() -> Result<(), Box<dyn std::error::Error + Send + Sync>> {
    let args: Vec<String> = std::env::args().collect();
    let arg = |name: &str| {
        args.windows(2)
            .find(|pair| pair[0] == name)
            .map(|pair| pair[1].clone())
    };
    if args.iter().any(|s| s == "--managed-stdio") {
        std::thread::spawn(|| {
            let mut buffer = [0u8; 1];
            loop {
                match std::io::Read::read(&mut std::io::stdin(), &mut buffer) {
                    Ok(0) | Err(_) => std::process::exit(0),
                    _ => {}
                }
            }
        });
    }
    let port: u16 = arg("--port")
        .unwrap_or_else(|| "17891".to_owned())
        .parse()?;
    let data = arg("--data-dir").map(PathBuf::from).unwrap_or_else(|| {
        PathBuf::from(std::env::var_os("LOCALAPPDATA").unwrap_or_default()).join("时迹")
    });
    let engine = Arc::new(Mutex::new(Engine::open(
        data.join("usage-tracker.db"),
        data.join("settings.json"),
    )?));
    let server = Arc::new(Server::http((std::net::Ipv4Addr::LOCALHOST, port))?);
    let mut workers = Vec::new();
    for _ in 0..4 {
        let engine = Arc::clone(&engine);
        let server = Arc::clone(&server);
        workers.push(std::thread::spawn(move || {
            for request in server.incoming_requests() {
                let local_host = request.headers().iter().find(|h|h.field.equiv("Host"))
                    .and_then(|h|url::Url::parse(&format!("http://{}",h.value.as_str())).ok())
                    .is_some_and(|u|matches!(u.host_str(),Some("127.0.0.1"|"localhost")));
                let response = if !local_host {
                    (403,serde_json::json!({"error":"Local host required"}))
                } else if request.url().len()>16384 {
                    (414,serde_json::json!({"error":"Request URI too long"}))
                } else if request.method() != &Method::Get {
                    (405, serde_json::json!({"error":"Only read-only GET statistics are supported"}))
                } else {
                    let parsed = url::Url::parse(&format!("http://127.0.0.1{}", request.url()));
                    match parsed {
                        Ok(url) => {
                            let path = url.path().strip_prefix("/api/stats").unwrap_or(url.path());
                            let query: HashMap<String, String> = url.query_pairs().into_owned().collect();
                            if request.headers().iter().any(|h| h.field.equiv("Origin") &&
                                url::Url::parse(h.value.as_str()).ok().is_none_or(|u| !matches!(u.host_str(), Some("127.0.0.1" | "localhost")))) {
                                (403, serde_json::json!({"error":"Local origin required"}))
                            } else {
                                let result = engine.lock().map_err(|_| "Statistics state unavailable".to_owned()).and_then(|mut e| {
                                    std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| e.handle(path,&query)))
                                        .unwrap_or_else(|_|Err("Statistics calculation failed".to_owned()))
                                });
                                match result {
                                    Ok(data) => (200, data),
                                    Err(error) => { eprintln!("Statistics request failed: {error}"); (500, serde_json::json!({"error":"Statistics failed; retry after confirming database and settings are available"})) }
                                }
                            }
                        }
                        Err(_) => (400, serde_json::json!({"error":"Invalid request"})),
                    }
                };
                let body = serde_json::to_vec(&response.1).unwrap_or_default();
                let _ = request.respond(Response::from_data(body).with_status_code(StatusCode(response.0))
                    .with_header(Header::from_bytes("Content-Type", "application/json; charset=utf-8").unwrap())
                    .with_header(Header::from_bytes("Cache-Control", "no-store").unwrap()));
            }
        }));
    }
    for worker in workers {
        let _ = worker.join();
    }
    Ok(())
}
