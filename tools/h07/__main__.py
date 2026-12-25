import argparse, json, sys
from feed import analyze

if __name__=="__main__":
    args=argparse.ArgumentParser()
    args.add_argument("input",nargs="?",default="-")
    args.add_argument("--live",action="store_true",help="Timestamp arrivals in a local test stream, never archives")
    opts=args.parse_args()
    if opts.live and opts.input!="-": args.error("live requires stdin")
    def emit(row):
        print(json.dumps(row,ensure_ascii=True,allow_nan=False),flush=True)
    with (sys.stdin if opts.input=="-" else open(opts.input,encoding="utf-8-sig")) as lines:
        for record in analyze(lines,emit if opts.live else None,opts.live):
            emit(record)
