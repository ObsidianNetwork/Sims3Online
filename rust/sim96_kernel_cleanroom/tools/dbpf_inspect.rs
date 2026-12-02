#![forbid(unsafe_code)]
//! `dbpf_inspect`: cleanroom DBPF v2.0 + TS3 RefPack/QFS validator and
//! aggregate summary CLI. Reports header validity, aggregate record counts,
//! byte totals, index fingerprint, and top resource type frequencies without
//! emitting extracted record strings or user-specific paths.

use std::process::ExitCode;

use sim96_kernel_cleanroom::dbpf::DbpfArchive;

fn main() -> ExitCode {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let mut path: Option<&str> = None;
    let mut verify_all = true;
    let mut top_n = 10usize;

    let mut i = 0usize;
    while i < args.len() {
        match args[i].as_str() {
            "-h" | "--help" => {
                println!(
                    "Usage: dbpf_inspect <archive.nhd|archive.package> [--no-decompress] [--top <N>]"
                );
                return ExitCode::SUCCESS;
            }
            "--no-decompress" => {
                verify_all = false;
                i += 1;
            }
            "--top" => {
                let Some(val) = args.get(i + 1) else {
                    eprintln!("dbpf_inspect: --top requires a count");
                    return ExitCode::from(1);
                };
                match val.parse::<usize>() {
                    Ok(n) => top_n = n,
                    Err(_) => {
                        eprintln!("dbpf_inspect: invalid --top count");
                        return ExitCode::from(1);
                    }
                }
                i += 2;
            }
            flag if flag.starts_with('-') => {
                eprintln!("dbpf_inspect: unknown flag {flag}");
                return ExitCode::from(1);
            }
            arg => {
                if path.is_some() {
                    eprintln!("dbpf_inspect: expected a single archive path");
                    return ExitCode::from(1);
                }
                path = Some(arg);
                i += 1;
            }
        }
    }

    let Some(archive_path) = path else {
        eprintln!("Usage: dbpf_inspect <archive.nhd|archive.package> [--no-decompress] [--top <N>]");
        return ExitCode::from(1);
    };

    let bytes = match std::fs::read(archive_path) {
        Ok(b) => b,
        Err(err) => {
            eprintln!("dbpf_inspect: failed to read archive: {err}");
            return ExitCode::from(1);
        }
    };

    let archive = match DbpfArchive::parse(&bytes) {
        Ok(a) => a,
        Err(err) => {
            eprintln!("dbpf_inspect: invalid DBPF archive: {err}");
            return ExitCode::from(2);
        }
    };

    if verify_all {
        if let Err(err) = archive.verify_all_records() {
            eprintln!("dbpf_inspect: RefPack verification failed: {err}");
            return ExitCode::from(2);
        }
    }

    let summary = archive.summary();
    println!(
        "dbpf_valid=true version={}.{} entries={} compressed={} raw={} compressed_bytes={} uncompressed_bytes={} verified_decompress={} index_fingerprint={:016x}",
        summary.major_version,
        summary.minor_version,
        summary.entry_count,
        summary.compressed_count,
        summary.raw_count,
        summary.total_compressed_bytes,
        summary.total_uncompressed_bytes,
        verify_all,
        summary.index_fingerprint,
    );

    if top_n > 0 && !summary.type_counts.is_empty() {
        let mut by_count: Vec<(u32, usize)> =
            summary.type_counts.iter().map(|(&t, &c)| (t, c)).collect();
        by_count.sort_by(|a, b| b.1.cmp(&a.1).then_with(|| a.0.cmp(&b.0)));
        for (type_id, count) in by_count.into_iter().take(top_n) {
            println!("type={type_id:#010x} count={count}");
        }
    }

    ExitCode::SUCCESS
}
