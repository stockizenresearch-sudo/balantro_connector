// mocktally imitates TallyPrime's XML-over-HTTP interface (port 9000) with a realistic company,
// so the connector can be tested end to end without Tally. Not shipped to users.
//
//	go run ./cmd/mocktally -port 9000
//	curl -X POST localhost:9000/mock/edit    (alter a random voucher)
//	curl -X POST localhost:9000/mock/delete  (delete a random voucher)
//	curl -X POST localhost:9000/mock/add     (add a voucher)
package main

import (
	"html"
	"bytes"
	"encoding/base64"
	"encoding/json"
	"encoding/xml"
	"flag"
	"fmt"
	"io"
	"log"
	"math/rand"
	"net/http"
	"regexp"
	"sort"
	"strconv"
	"strings"
	"sync"
	"time"
	"unicode/utf16"
)

type ledger struct {
	Name, Parent, GSTIN, State string
	Opening                    int64 // paise, Dr negative
	Alter, MID                 int64 // set for ledgers created or edited after start
}
type group struct {
	Name, Parent string
	Revenue      bool
}
type item struct {
	Name, Parent, Unit string
	OpenQty            float64
	OpenVal            int64
}
type line struct {
	Ledger string
	Amt    int64 // Dr negative
	Bill   string
	BillT  string
}
type invLine struct {
	Item   string
	Qty    float64
	Rate   int64
	Amt    int64 // signed like Tally
	Ledger string
}
type voucher struct {
	GUID              string
	MasterID, AlterID int64
	Date              time.Time
	Type, Number      string
	Narration, Party  string
	Cancelled, Opt    bool
	Invoice           bool
	PostDated         bool // 1.7.14 tests: ISPOSTDATED
	NonAcc            bool // 1.7.14 tests: Tally leaves it out of ledger balances and stock (orders, a post-dated voucher not yet counted)
	Lines             []line
	Items             []invLine
}

type manualValue struct {
	Date  time.Time
	Value int64 // paise, positive
}

type company struct {
	manual     []manualValue // hand-entered closing stock (integration = No)
	Name, GUID string
	BooksFrom  time.Time
	groups     []group
	ledgers    []ledger
	items      []item
	vtypes     [][2]string
	units      []string
	vouchers   map[string]*voucher
	alter      int64
	altMst     int64
	altVch     int64
	nextMaster int64
	mstAlter   map[string]int64
}

var rejectLedger string

// 1.7.1 (tests only): what the company list reports, to test the company check of the Connector.
var (
	reportGUID = map[int]string{} // index in companies -> GUID reported instead of the real one ("" = no GUID)
	dupOpen    bool               // also list a second open company with the name of companies[0] and another GUID
	twinOpen   bool               // also list a copy of companies[0] under another name with the SAME GUID
)

var (
	mu          sync.Mutex
	companies   []*company
	rng         = rand.New(rand.NewSource(42))
	utf8Out     = flag.Bool("utf8", false, "answer in UTF-8 instead of UTF-16")
	noCounter   = flag.Bool("no-counters", false, "simulate a Tally that does not report AltMstId/AltVchId")
	perYear     = flag.Int("per-year", 1700, "vouchers per year for the main company")
	keepRemote  = flag.Bool("keep-remoteid", false, "use the imported REMOTEID as the voucher GUID")
	manualStock = flag.Bool("manual-stock", false, "main company keeps closing stock by hand on a Stock-in-Hand ledger (integration = No)")
)

func main() {
	port := flag.Int("port", 9000, "port")
	flag.Parse()
	companies = []*company{build("Shah Traders Pvt Ltd", "a1b2c3d4-0000-4c1e-9f00-000000000001", 2022, *perYear), build("શ્રી ગણેશ એન્ટરપ્રાઇઝ", "e5f6a7b8-0000-4c1e-9f00-000000000002", 2024, 300)}
	if *manualStock {
		c := companies[0]
		// opening stock 5,44,600 entered on the ledger; capital raised so the openings balance
		c.ledgers = append(c.ledgers, ledger{Name: "Closing Stock", Parent: "Stock-in-Hand", Opening: -54460000})
		for i := range c.ledgers {
			if c.ledgers[i].Name == "Capital A/c" {
				c.ledgers[i].Opening += 54460000
			}
		}
		for y := c.BooksFrom.Year(); y <= time.Now().Year(); y++ {
			c.manual = append(c.manual, manualValue{time.Date(y+1, 3, 31, 0, 0, 0, 0, time.UTC), int64(600000+100000*(y-c.BooksFrom.Year())) * 100})
		}
	}
	http.HandleFunc("/", handle)
	http.HandleFunc("/mock/edit", mutate("edit"))
	http.HandleFunc("/mock/delete", mutate("delete"))
	http.HandleFunc("/mock/add", mutate("add"))
	http.HandleFunc("/mock/addspecial", addSpecial)
	http.HandleFunc("/mock/setvch", setVch)
	http.HandleFunc("/mock/reject", func(w http.ResponseWriter, r *http.Request) {
		mu.Lock()
		rejectLedger = r.URL.Query().Get("ledger")
		mu.Unlock()
		fmt.Fprintf(w, "imports using %q will be rejected\n", rejectLedger)
	})
	http.HandleFunc("/mock/editledger", func(w http.ResponseWriter, r *http.Request) {
		mu.Lock()
		defer mu.Unlock()
		c := companies[0]
		i := len(c.ledgers) / 2
		a := c.next()
		c.ledgers[i].Alter = a
		c.altMst = a
		fmt.Fprintf(w, "edited ledger %s\n", c.ledgers[i].Name)
	})
	http.HandleFunc("/api/v1/emp_sign_in", empSignIn)
	http.HandleFunc("/mock/stats", func(w http.ResponseWriter, r *http.Request) {
		mu.Lock()
		defer mu.Unlock()
		json.NewEncoder(w).Encode(map[string]any{"requests": statReq, "bytes": statBytes})
		if r.URL.Query().Get("reset") == "1" {
			statReq = map[string]int{}
			statBytes = 0
		}
	})
	http.HandleFunc("/mock/edit2425", change2425("edit"))
	http.HandleFunc("/mock/delete2425", change2425("delete"))
	http.HandleFunc("/mock/swap2425", change2425("swap"))
	http.HandleFunc("/mock/move2425", change2425("move"))
	http.HandleFunc("/mock/edititem", func(w http.ResponseWriter, r *http.Request) {
		mu.Lock()
		defer mu.Unlock()
		c := companies[0]
		c.items[0].OpenVal += 1000000
		itemBump = c.next()
		c.altMst = c.alter
		fmt.Fprintf(w, "item %s opening value now %d\n", c.items[0].Name, c.items[0].OpenVal)
	})
	http.HandleFunc("/mock/edititemsilent", func(w http.ResponseWriter, r *http.Request) {
		// a change the connector cannot see from AlterIDs (to test that the daily stock check catches it)
		mu.Lock()
		defer mu.Unlock()
		companies[0].items[1].OpenVal += 500000
		fmt.Fprint(w, "item changed without a new AlterID\n")
	})
	http.HandleFunc("/mock/companyguid", func(w http.ResponseWriter, r *http.Request) {
		mu.Lock()
		defer mu.Unlock()
		q := r.URL.Query()
		if q.Get("reset") == "1" {
			reportGUID = map[int]string{}
			dupOpen, twinOpen = false, false
			fmt.Fprint(w, "company list reset\n")
			return
		}
		reportGUID[0] = q.Get("guid")
		fmt.Fprintf(w, "company 0 now reports GUID %q\n", reportGUID[0])
	})
	http.HandleFunc("/mock/duplicateopen", func(w http.ResponseWriter, r *http.Request) {
		mu.Lock()
		defer mu.Unlock()
		dupOpen = r.URL.Query().Get("on") == "1"
		fmt.Fprintf(w, "duplicate name open: %v\n", dupOpen)
	})
	http.HandleFunc("/mock/twinopen", func(w http.ResponseWriter, r *http.Request) {
		mu.Lock()
		defer mu.Unlock()
		twinOpen = r.URL.Query().Get("on") == "1"
		fmt.Fprintf(w, "copy with the same GUID open: %v\n", twinOpen)
	})
	// 1.7.17 tests: the lines of every voucher of a type (JSON), to check debit / credit sides
	http.HandleFunc("/mock/vouchers", func(w http.ResponseWriter, r *http.Request) {
		mu.Lock()
		defer mu.Unlock()
		type ol struct {
			Ledger string
			Amt    int64
		}
		type ov struct {
			Type, Number, Narration, Date string
			Lines                         []ol
		}
		out := []ov{}
		for _, c := range companies {
			for _, v := range c.vouchers {
				if r.URL.Query().Get("type") != "" && v.Type != r.URL.Query().Get("type") {
					continue
				}
				o := ov{Type: v.Type, Number: v.Number, Narration: v.Narration, Date: v.Date.Format("2006-01-02")}
				for _, l := range v.Lines {
					o.Lines = append(o.Lines, ol{l.Ledger, l.Amt})
				}
				out = append(out, o)
			}
		}
		w.Header().Set("Content-Type", "application/json")
		json.NewEncoder(w).Encode(out)
	})
	http.HandleFunc("/mock/count", func(w http.ResponseWriter, r *http.Request) {
		mu.Lock()
		defer mu.Unlock()
		fmt.Fprintf(w, "%d\n", len(companies[0].vouchers))
	})
	log.Printf("mock Tally on :%d", *port)
	log.Fatal(http.ListenAndServe(fmt.Sprintf(":%d", *port), nil))
}

// ---------------------------------------------------------------- data

func (c *company) next() int64 { c.alter++; return c.alter }

func build(name, guid string, startYear int, perYear int) *company {
	c := &company{Name: name, GUID: guid, BooksFrom: time.Date(startYear, 4, 1, 0, 0, 0, 0, time.UTC), vouchers: map[string]*voucher{}, mstAlter: map[string]int64{}}
	std := []group{{"Capital Account", "", false}, {"Loans (Liability)", "", false}, {"Current Liabilities", "", false}, {"Fixed Assets", "", false},
		{"Investments", "", false}, {"Current Assets", "", false}, {"Branch / Divisions", "", false}, {"Misc. Expenses (ASSET)", "", false},
		{"Suspense A/c", "", false}, {"Sales Accounts", "", true}, {"Purchase Accounts", "", true}, {"Direct Incomes", "", true},
		{"Direct Expenses", "", true}, {"Indirect Incomes", "", true}, {"Indirect Expenses", "", true},
		{"Reserves & Surplus", "Capital Account", false}, {"Bank Accounts", "Current Assets", false}, {"Cash-in-Hand", "Current Assets", false},
		{"Deposits (Asset)", "Current Assets", false}, {"Loans & Advances (Asset)", "Current Assets", false}, {"Stock-in-Hand", "Current Assets", false},
		{"Sundry Debtors", "Current Assets", false}, {"Duties & Taxes", "Current Liabilities", false}, {"Provisions", "Current Liabilities", false},
		{"Sundry Creditors", "Current Liabilities", false}, {"Bank OD A/c", "Loans (Liability)", false}, {"Secured Loans", "Loans (Liability)", false},
		{"Unsecured Loans", "Loans (Liability)", false}, {"Surat Debtors", "Sundry Debtors", false},
		// 1.7.17 tests: a company that shows "Bank OCC A/c" by that name, and a user sub-group of Bank OD A/c
		{"Bank OCC A/c", "Loans (Liability)", false}, {"Cash Credit Accounts", "Bank OD A/c", false}}
	c.groups = std
	c.ledgers = []ledger{
		{Name: "Cash", Parent: "Cash-in-Hand", Opening: -5000000}, {Name: "HDFC Bank", Parent: "Bank Accounts", Opening: -25000000},
		{Name: "ICICI OD", Parent: "Bank OD A/c"}, {Name: "Axis OCC", Parent: "Bank OCC A/c"}, {Name: "SBI Cash Credit", Parent: "Cash Credit Accounts"},
		{Name: "Capital A/c", Parent: "Capital Account", Opening: 30000000}, {Name: "Profit & Loss A/c", Parent: "Primary"},
		{Name: "Sales GST 18%", Parent: "Sales Accounts"}, {Name: "Purchase GST 18%", Parent: "Purchase Accounts"},
		{Name: "CGST", Parent: "Duties & Taxes"}, {Name: "SGST", Parent: "Duties & Taxes"}, {Name: "IGST", Parent: "Duties & Taxes"},
		{Name: "Rent", Parent: "Indirect Expenses"}, {Name: "Salary", Parent: "Indirect Expenses"}, {Name: "Electricity", Parent: "Indirect Expenses"},
		{Name: "Freight Inward", Parent: "Direct Expenses"}, {Name: "Interest Received", Parent: "Indirect Incomes"},
		{Name: "Suspense", Parent: "Suspense A/c"}, {Name: "Round Off", Parent: "Indirect Expenses"}, {Name: "Sales GST 12%", Parent: "Sales Accounts"},
		{Name: "Bank Charges", Parent: "Indirect Expenses"},
	}
	debtors := []string{"Patel & Sons", "Mehta Textiles", "Desai Enterprises", "Shree Krishna Traders", "Joshi Brothers", "Ambika Steel",
		"Rajkot Hardware", "Vadodara Pipes", "Om Sai Agencies", "Bharat Industries", "Surya Polymers", "Kothari & Co \"Surat\"",
		"Navkar Sales", "Jalaram Traders", "Mahalaxmi Stores", "Gujarat Fabricators", "Siddhi Vinayak", "Pooja Electricals"}
	for i, d := range debtors {
		parent := "Sundry Debtors"
		if i%4 == 0 {
			parent = "Surat Debtors"
		}
		gst := ""
		if i%5 != 3 {
			gst = fmt.Sprintf("24AAB%cC%04dF1Z%d", 'A'+i%26, 1000+i, i%10)
		}
		c.ledgers = append(c.ledgers, ledger{Name: d, Parent: parent, GSTIN: gst, State: "Gujarat"})
	}
	for i, cr := range []string{"Tata Steel Ltd", "Jindal Supply", "Ahmedabad Metals", "Kalpataru Suppliers", "Reliance Polymers", "National Fittings", "Shiv Shakti Logistics"} {
		c.ledgers = append(c.ledgers, ledger{Name: cr, Parent: "Sundry Creditors", GSTIN: fmt.Sprintf("24AAC%cD%04dG1Z%d", 'A'+i, 2000+i, i), State: "Gujarat"})
	}
	c.units = []string{"Nos", "Kgs", "Mtr"}
	for i, it := range []string{"MS Pipe 1in", "MS Pipe 2in", "GI Sheet 18G", "Steel Rod 8mm", "Steel Rod 12mm", "Elbow 1in", "Valve 2in", "PVC Pipe 4in", "Copper Wire", "Angle 40x40", "Flange 2in", "Bolt M12"} {
		u := c.units[i%3]
		c.items = append(c.items, item{Name: it, Parent: "Primary", Unit: u, OpenQty: float64(50 + i*10), OpenVal: int64(50+i*10) * int64(200+i*35) * 100})
	}
	c.vtypes = [][2]string{{"Sales", "Sales"}, {"Purchase", "Purchase"}, {"Receipt", "Receipt"}, {"Payment", "Payment"}, {"Journal", "Journal"},
		{"Contra", "Contra"}, {"Credit Note", "Credit Note"}, {"Debit Note", "Debit Note"}, {"Sales GST", "Sales"},
		// 1.7.14 tests: order / note types, a custom type derived from Sales Order, and a Receipt type with "Order" in its name
		{"Sales Order", "Sales Order"}, {"Purchase Order", "Purchase Order"}, {"Delivery Note", "Delivery Note"},
		{"Customer Order Book", "Sales Order"}, {"Order Advance Receipt", "Receipt"}}
	for range c.groups {
		c.next()
	}
	for range c.ledgers {
		c.next()
	}
	for range c.items {
		c.next()
	}
	c.altMst = c.alter
	if c.altMst < 200 {
		c.altMst = 200 // above every generated master AlterID
	}

	nums := map[string]int{}
	end := time.Now()
	for y := startYear; ; y++ {
		fyStart := time.Date(y, 4, 1, 0, 0, 0, 0, time.UTC)
		if fyStart.After(end) {
			break
		}
		n := perYear
		if fyStart.AddDate(1, 0, 0).After(end) {
			n = int(float64(perYear) * end.Sub(fyStart).Hours() / (365 * 24))
		}
		days := 365
		if el := int(end.Sub(fyStart).Hours() / 24); el < days {
			days = max(1, el)
		}
		var dates []time.Time
		for i := 0; i < n; i++ {
			d := fyStart.AddDate(0, 0, rng.Intn(days))
			if d.After(end) {
				d = end
			}
			dates = append(dates, d)
		}
		sort.Slice(dates, func(i, j int) bool { return dates[i].Before(dates[j]) })
		for _, d := range dates {
			v := c.randomVoucher(d, debtors, nums)
			c.vouchers[v.GUID] = v
		}
	}
	c.altVch = c.alter
	return c
}

func (c *company) randomVoucher(d time.Time, debtors []string, nums map[string]int) *voucher {
	c.nextMaster++
	v := &voucher{GUID: fmt.Sprintf("%s-%08x", c.GUID[:8], c.nextMaster), MasterID: c.nextMaster, AlterID: c.next(), Date: d}
	creditors := []string{"Tata Steel Ltd", "Jindal Supply", "Ahmedabad Metals", "Kalpataru Suppliers", "Reliance Polymers", "National Fittings"}
	r := rng.Intn(100)
	switch {
	case r < 38: // sales invoice with items
		v.Type, v.Invoice = []string{"Sales", "Sales GST"}[rng.Intn(2)], true
		v.Party = debtors[rng.Intn(len(debtors))]
		var base int64
		for k := 0; k < 1+rng.Intn(3); k++ {
			it := c.items[rng.Intn(len(c.items))]
			q := float64(1 + rng.Intn(40))
			rate := int64(200+rng.Intn(1800)) * 100
			amt := int64(q) * rate
			base += amt
			v.Items = append(v.Items, invLine{Item: it.Name, Qty: q, Rate: rate, Amt: amt, Ledger: "Sales GST 18%"})
		}
		tax := base * 9 / 100
		v.Lines = []line{{Ledger: v.Party, Amt: -(base + 2*tax), Bill: "", BillT: "New Ref"}, {Ledger: "CGST", Amt: tax}, {Ledger: "SGST", Amt: tax}}
		v.Narration = "Being goods sold"
	case r < 55: // purchase invoice
		v.Type, v.Invoice = "Purchase", true
		v.Party = creditors[rng.Intn(len(creditors))]
		var base int64
		for k := 0; k < 1+rng.Intn(2); k++ {
			it := c.items[rng.Intn(len(c.items))]
			q := float64(5 + rng.Intn(80))
			rate := int64(150+rng.Intn(1200)) * 100
			amt := int64(q) * rate
			base += amt
			v.Items = append(v.Items, invLine{Item: it.Name, Qty: q, Rate: rate, Amt: -amt, Ledger: "Purchase GST 18%"})
		}
		tax := base * 9 / 100
		v.Lines = []line{{Ledger: v.Party, Amt: base + 2*tax, BillT: "New Ref"}, {Ledger: "CGST", Amt: -tax}, {Ledger: "SGST", Amt: -tax}}
		v.Narration = "Purchase as per bill"
	case r < 75: // receipt
		v.Type = "Receipt"
		v.Party = debtors[rng.Intn(len(debtors))]
		amt := int64(5000+rng.Intn(150000)) * 100
		v.Lines = []line{{Ledger: "HDFC Bank", Amt: -amt}, {Ledger: v.Party, Amt: amt, BillT: "Agst Ref"}}
		v.Narration = fmt.Sprintf("UPI/%d/received", 300000000+rng.Intn(99999999))
	case r < 90: // payment
		v.Type = "Payment"
		exp := []string{"Rent", "Salary", "Electricity", "Freight Inward"}[rng.Intn(4)]
		if rng.Intn(2) == 0 {
			exp = creditors[rng.Intn(len(creditors))]
			v.Party = exp
		}
		amt := int64(1000+rng.Intn(90000)) * 100
		v.Lines = []line{{Ledger: exp, Amt: -amt}, {Ledger: []string{"HDFC Bank", "Cash"}[rng.Intn(2)], Amt: amt}}
		v.Narration = "Paid " + strings.ToLower(exp)
	case r < 95:
		v.Type = "Contra"
		amt := int64(10000+rng.Intn(40000)) * 100
		v.Lines = []line{{Ledger: "Cash", Amt: -amt}, {Ledger: "HDFC Bank", Amt: amt}}
		v.Narration = "Cash withdrawn"
	default:
		v.Type = "Journal"
		amt := int64(100+rng.Intn(5000)) * 100
		v.Lines = []line{{Ledger: "HDFC Bank", Amt: -amt}, {Ledger: "Interest Received", Amt: amt}}
		v.Narration = "Interest credited by bank"
	}
	nums[v.Type]++
	v.Number = strconv.Itoa(nums[v.Type])
	if v.Invoice && v.Type != "Purchase" {
		v.Number = fmt.Sprintf("GT/%d", nums[v.Type])
	}
	for i := range v.Lines {
		if v.Lines[i].BillT != "" {
			v.Lines[i].Bill = "BILL-" + v.Number
		}
	}
	if rng.Intn(150) == 0 {
		v.Cancelled = true
	}
	if rng.Intn(200) == 0 {
		v.Opt = true
	}
	return v
}

func mutate(kind string) http.HandlerFunc {
	return func(w http.ResponseWriter, r *http.Request) {
		mu.Lock()
		defer mu.Unlock()
		c := companies[0]
		var keys []string
		for k := range c.vouchers {
			keys = append(keys, k)
		}
		sort.Strings(keys)
		v := c.vouchers[keys[rng.Intn(len(keys))]]
		switch kind {
		case "edit":
			v.AlterID = c.next()
			for i := range v.Lines {
				v.Lines[i].Amt += map[bool]int64{true: -10000, false: 10000}[v.Lines[i].Amt < 0] * 0
			}
			v.Narration += " (edited)"
			c.altVch = c.alter
			fmt.Fprintf(w, "edited %s %s %s\n", v.GUID, v.Type, v.Number)
		case "delete":
			delete(c.vouchers, v.GUID)
			fmt.Fprintf(w, "deleted %s %s %s %s\n", v.GUID, v.Date.Format("2006-01-02"), v.Type, v.Number)
		case "add":
			nv := c.randomVoucher(time.Now().AddDate(0, 0, -1), []string{"Patel & Sons"}, map[string]int{})
			nv.Number = "NEW-" + strconv.FormatInt(nv.MasterID, 10)
			c.vouchers[nv.GUID] = nv
			c.altVch = c.alter
			fmt.Fprintf(w, "added %s\n", nv.GUID)
		}
	}
}

// ---------------------------------------------------------------- request handling

var (
	reAlter = regexp.MustCompile(`\$AlterID > (\d+) AND \$AlterID <= (\d+)`)
	reAlter1 = regexp.MustCompile(`\$AlterID > (\d+)`)
	reCountDates = regexp.MustCompile(`\$Date >= \$\$Date:"([^"]+)" AND \$Date <= \$\$Date:"([^"]+)"`)
	reGUID  = regexp.MustCompile(`\$GUID = "([^"]+)"`)
	reName  = regexp.MustCompile(`\$Name = "((?:[^"]|"")*)"`)
)

type req struct {
	Company, Type, Fetch, Filter, From, To string
}

func parseReq(b []byte) (req, error) {
	if len(b) > 1 && b[1] == 0 {
		u := make([]uint16, len(b)/2)
		for i := range u {
			u[i] = uint16(b[2*i]) | uint16(b[2*i+1])<<8
		}
		b = []byte(string(utf16.Decode(u)))
	}
	var env struct {
		Statics struct {
			Company string `xml:"SVCURRENTCOMPANY"`
			From    string `xml:"SVFROMDATE"`
			To      string `xml:"SVTODATE"`
		} `xml:"BODY>DESC>STATICVARIABLES"`
		Coll struct {
			Type  string `xml:"TYPE"`
			Fetch string `xml:"FETCH"`
		} `xml:"BODY>DESC>TDL>TDLMESSAGE>COLLECTION"`
		System string `xml:"BODY>DESC>TDL>TDLMESSAGE>SYSTEM"`
	}
	err := xml.Unmarshal(b, &env)
	return req{env.Statics.Company, env.Coll.Type, env.Coll.Fetch, env.System, env.Statics.From, env.Statics.To}, err
}

func handle(w http.ResponseWriter, r *http.Request) {
	if r.Method != http.MethodPost {
		fmt.Fprint(w, "<RESPONSE>TallyPrime Server is Running</RESPONSE>")
		return
	}
	b, _ := io.ReadAll(r.Body)
	mu.Lock()
	defer mu.Unlock()
	if txt := decodeBody(b); strings.Contains(txt, "<TALLYREQUEST>Import Data</TALLYREQUEST>") {
		statReq["Import"]++
		send(w, handleImport(txt))
		return
	}
	if txt := decodeBody(b); strings.Contains(txt, "TSyncCountColl") {
		statReq["Count"]++
		send(w, countReply(txt))
		return
	}
	q, err := parseReq(b)
	{
		k := q.Type
		if txt := decodeBody(b); strings.Contains(txt, "<ID>Stock Summary</ID>") {
			k = "Report:Stock Summary"
		} else if strings.Contains(txt, "Import Data") {
			k = "Import"
		} else if k == "Voucher" && strings.Contains(q.Fetch, "AllLedgerEntries") {
			k = "Voucher(full)"
		} else if k == "Voucher" {
			k = "Voucher(ids)"
		}
		if k == "" {
			k = "other"
		}
		statReq[k]++
	}
	if txt := decodeBody(b); strings.Contains(txt, "<ID>Stock Summary</ID>") {
		send(w, stockSummary(q))
		return
	}
	var out bytes.Buffer
	out.WriteString(`<ENVELOPE><HEADER><VERSION>1</VERSION><STATUS>1</STATUS></HEADER><BODY><DESC></DESC><DATA><COLLECTION>`)
	if err != nil || q.Type == "" {
		send(w, `<RESPONSE>Unknown Request, cannot be processed</RESPONSE>`)
		return
	}
	if q.Type == "Company" {
		type listed struct {
			c          *company
			name, guid string
		}
		var list []listed
		for i, c := range companies {
			g := c.GUID
			if v, ok := reportGUID[i]; ok {
				g = v
			}
			list = append(list, listed{c, c.Name, g})
		}
		if dupOpen {
			list = append(list, listed{companies[0], companies[0].Name, "d0d0d0d0-0000-4c1e-9f00-00000000dup1"})
		}
		if twinOpen {
			list = append(list, listed{companies[0], companies[0].Name + " (copy)", companies[0].GUID})
		}
		for _, x := range list {
			c := x.c
			if m := reName.FindStringSubmatch(q.Filter); m != nil && !strings.EqualFold(strings.ReplaceAll(m[1], `""`, `"`), x.name) {
				continue
			}
			ams, avc := c.altMst, c.altVch
			if *noCounter {
				ams, avc = 0, 0
			}
			fmt.Fprintf(&out, `<COMPANY NAME="%s" RESERVEDNAME=""><NAME TYPE="String">%s</NAME><GUID TYPE="String">%s</GUID><BOOKSFROM TYPE="Date">%s</BOOKSFROM><STARTINGFROM TYPE="Date">%s</STARTINGFROM><ALTMSTID TYPE="Number"> %d</ALTMSTID><ALTVCHID TYPE="Number"> %d</ALTVCHID><ISINTEGRATED TYPE="Logical">%s</ISINTEGRATED></COMPANY>`,
				e(x.name), e(x.name), x.guid, c.BooksFrom.Format("20060102"), c.BooksFrom.Format("20060102"), ams, avc, yn(c.manual == nil))
		}
		out.WriteString(`</COLLECTION></DATA></BODY></ENVELOPE>`)
		send(w, out.String())
		return
	}
	var c *company
	for _, x := range companies {
		if strings.EqualFold(x.Name, q.Company) {
			c = x
		}
	}
	if c == nil {
		send(w, fmt.Sprintf(`<ENVELOPE><HEADER><VERSION>1</VERSION><STATUS>0</STATUS></HEADER><BODY><DATA><LINEERROR>Could not find Company '%s'</LINEERROR></DATA></BODY></ENVELOPE>`, e(q.Company)))
		return
	}
	from, _ := time.Parse("20060102", q.From)
	to, _ := time.Parse("20060102", q.To)
	switch q.Type {
	case "Group":
		for i, g := range c.groups {
			parent := "&#4; Primary"
			if g.Parent != "" {
				parent = e(g.Parent)
			}
			fmt.Fprintf(&out, `<GROUP NAME="%s" RESERVEDNAME="%s"><PARENT TYPE="String">%s</PARENT><GUID TYPE="String">%s-g%d</GUID><MASTERID TYPE="Number"> %d</MASTERID><ALTERID TYPE="Number"> %d</ALTERID><ISREVENUE TYPE="Logical">%s</ISREVENUE></GROUP>`,
				e(g.Name), e(g.Name), parent, c.GUID[:8], i, 100+i, i+1, yn(g.Revenue || inheritsRevenue(c, g)))
		}
	case "Ledger":
		bal := c.closingBalances(from, to)
		for i, l := range c.ledgers {
			fmt.Fprintf(&out, `<LEDGER NAME="%s" RESERVEDNAME=""><ADDRESS.LIST TYPE="String"><ADDRESS>Shop %d, Ring Road</ADDRESS><ADDRESS>Surat</ADDRESS></ADDRESS.LIST><PARENT TYPE="String">%s</PARENT><GUID TYPE="String">%s-l%d</GUID><MASTERID TYPE="Number"> %d</MASTERID><ALTERID TYPE="Number"> %d</ALTERID><OPENINGBALANCE TYPE="Amount">%s</OPENINGBALANCE><CLOSINGBALANCE TYPE="Amount">%s</CLOSINGBALANCE><PARTYGSTIN TYPE="String">%s</PARTYGSTIN><LEDSTATENAME TYPE="String">%s</LEDSTATENAME><ISBILLWISEON TYPE="Logical">%s</ISBILLWISEON></LEDGER>`,
				e(l.Name), i+1, e(l.Parent), c.GUID[:8], i, pick(l.MID, int64(500+i)), pick(l.Alter, int64(50+i)), amt(l.Opening), amt(bal[l.Name]), l.GSTIN, l.State, yn(strings.Contains(l.Parent, "Debtors") || strings.Contains(l.Parent, "Creditors")))
		}
	case "VoucherType":
		for i, t := range c.vtypes {
			fmt.Fprintf(&out, `<VOUCHERTYPE NAME="%s" RESERVEDNAME=""><PARENT TYPE="String">%s</PARENT><GUID TYPE="String">%s-t%d</GUID><MASTERID TYPE="Number"> %d</MASTERID><ALTERID TYPE="Number"> %d</ALTERID><NUMBERINGMETHOD TYPE="String">Automatic</NUMBERINGMETHOD></VOUCHERTYPE>`,
				e(t[0]), e(t[1]), c.GUID[:8], i, 900+i, 90+i)
		}
	case "Unit":
		for i, u := range c.units {
			fmt.Fprintf(&out, `<UNIT NAME="%s" RESERVEDNAME=""><NAME TYPE="String">%s</NAME><ISSIMPLEUNIT TYPE="Logical">Yes</ISSIMPLEUNIT><GUID TYPE="String">%s-u%d</GUID><MASTERID TYPE="Number"> %d</MASTERID><ALTERID TYPE="Number"> %d</ALTERID></UNIT>`, u, u, c.GUID[:8], i, 950+i, 95+i)
		}
	case "StockItem":
		vals, qtys := c.stockPosition(to)
		for i, it := range c.items {
			fmt.Fprintf(&out, `<STOCKITEM NAME="%s" RESERVEDNAME=""><PARENT TYPE="String">&#4; Primary</PARENT><BASEUNITS TYPE="String">%s</BASEUNITS><GUID TYPE="String">%s-s%d</GUID><MASTERID TYPE="Number"> %d</MASTERID><ALTERID TYPE="Number"> %d</ALTERID><OPENINGBALANCE TYPE="Quantity"> %g %s</OPENINGBALANCE><OPENINGVALUE TYPE="Amount">%s</OPENINGVALUE><CLOSINGBALANCE TYPE="Quantity"> %g %s</CLOSINGBALANCE><CLOSINGVALUE TYPE="Amount">%s</CLOSINGVALUE></STOCKITEM>`,
				e(it.Name), it.Unit, c.GUID[:8], i, 1000+i, int64(100+i)+map[bool]int64{true: itemBump}[i == 0], it.OpenQty, it.Unit, amt(-it.OpenVal), qtys[it.Name], it.Unit, amt(-vals[it.Name]))
		}
	case "Godown":
		fmt.Fprintf(&out, `<GODOWN NAME="Main Location" RESERVEDNAME="Main Location"><GUID TYPE="String">%s-gd0</GUID><MASTERID TYPE="Number"> 1200</MASTERID><ALTERID TYPE="Number"> 120</ALTERID></GODOWN>`, c.GUID[:8])
	case "Voucher":
		var list []*voucher
		for _, v := range c.vouchers {
			list = append(list, v)
		}
		sort.Slice(list, func(i, j int) bool { return list[i].AlterID < list[j].AlterID })
		var guids map[string]bool
		if ms := reGUID.FindAllStringSubmatch(q.Filter, -1); ms != nil {
			guids = map[string]bool{}
			for _, m := range ms {
				guids[m[1]] = true
			}
		}
		am := reAlter.FindStringSubmatch(q.Filter)
		var lo, hi int64 = 0, 1 << 62
		if am != nil {
			lo, _ = strconv.ParseInt(am[1], 10, 64)
			hi, _ = strconv.ParseInt(am[2], 10, 64)
		} else if a1 := reAlter1.FindStringSubmatch(q.Filter); a1 != nil {
			lo, _ = strconv.ParseInt(a1[1], 10, 64)
		}
		full := strings.Contains(q.Fetch, "AllLedgerEntries")
		for _, v := range list {
			if v.AlterID <= lo || v.AlterID > hi {
				continue
			}
			if guids != nil && !guids[v.GUID] {
				continue
			}
			if !from.IsZero() && (v.Date.Before(from) || v.Date.After(to)) {
				continue
			}
			writeVoucher(&out, v, full)
		}
	default:
		// other master types: empty collection
	}
	out.WriteString(`</COLLECTION></DATA></BODY></ENVELOPE>`)
	send(w, out.String())
}

func inheritsRevenue(c *company, g group) bool {
	for p := g.Parent; p != ""; {
		found := false
		for _, x := range c.groups {
			if x.Name == p {
				if x.Revenue {
					return true
				}
				p, found = x.Parent, true
				break
			}
		}
		if !found {
			break
		}
	}
	return false
}

func isRevenueLedger(c *company, l ledger) bool {
	for _, g := range c.groups {
		if g.Name == l.Parent {
			return g.Revenue || inheritsRevenue(c, g)
		}
	}
	return false
}

func fyStart(t time.Time) time.Time {
	y := t.Year()
	if t.Month() < 4 {
		y--
	}
	return time.Date(y, 4, 1, 0, 0, 0, 0, time.UTC)
}

// closingBalances mimics Tally: balance-sheet ledgers accumulate; revenue ledgers show only the
// current financial year (of `to`) and earlier years' results sit in Profit & Loss A/c.
func (c *company) closingBalances(from, to time.Time) map[string]int64 {
	if to.IsZero() {
		to = time.Date(2100, 1, 1, 0, 0, 0, 0, time.UTC)
	}
	fs := fyStart(to)
	rev := map[string]bool{}
	out := map[string]int64{}
	for _, l := range c.ledgers {
		rev[l.Name] = isRevenueLedger(c, l)
		if !rev[l.Name] {
			out[l.Name] = l.Opening
		}
	}
	if fs.After(c.BooksFrom) {
		var prev, open int64
		if c.manual != nil {
			prev, open = c.manualAt(fs.AddDate(0, 0, -1)), 54460000
		} else {
			for _, v := range c.stockValues(fs.AddDate(0, 0, -1)) {
				prev += v
			}
			for _, it := range c.items {
				open += it.OpenVal
			}
		}
		out["Profit & Loss A/c"] += prev - open
	}
	if c.manual != nil {
		out["Closing Stock"] = -c.manualAt(to) // Tally shows the hand-entered value for the date
	}
	for _, v := range c.vouchers {
		if v.Cancelled || v.Opt || v.NonAcc || v.Date.After(to) {
			continue
		}
		add := func(led string, a int64) {
			if rev[led] && v.Date.Before(fs) {
				out["Profit & Loss A/c"] += a
			} else {
				out[led] += a
			}
		}
		for _, l := range v.Lines {
			add(l.Ledger, l.Amt)
		}
		for _, it := range v.Items {
			add(it.Ledger, it.Amt)
		}
	}
	return out
}

func writeVoucher(b *bytes.Buffer, v *voucher, full bool) {
	view := "Accounting Voucher View"
	if v.Invoice {
		view = "Invoice Voucher View"
	}
	fmt.Fprintf(b, `<VOUCHER REMOTEID="%s" VCHKEY="%s:0000000a" VCHTYPE="%s" ACTION="Create" OBJVIEW="%s">`, v.GUID, v.GUID, e(v.Type), view)
	fmt.Fprintf(b, `<DATE TYPE="Date">%s</DATE><GUID TYPE="String">%s</GUID><VOUCHERTYPENAME TYPE="String">%s</VOUCHERTYPENAME><MASTERID TYPE="Number"> %d</MASTERID><ALTERID TYPE="Number"> %d</ALTERID>`,
		v.Date.Format("20060102"), v.GUID, e(v.Type), v.MasterID, v.AlterID)
	if !full {
		fmt.Fprintf(b, `<VOUCHERNUMBER TYPE="String">%s</VOUCHERNUMBER>`, e(v.Number))
		if v.PostDated {
			b.WriteString(`<ISPOSTDATED TYPE="Logical">Yes</ISPOSTDATED>`)
		}
		b.WriteString(`</VOUCHER>`)
		return
	}
	if v.PostDated {
		b.WriteString(`<ISPOSTDATED TYPE="Logical">Yes</ISPOSTDATED>`)
	}
	fmt.Fprintf(b, `<VOUCHERNUMBER TYPE="String">%s</VOUCHERNUMBER><NARRATION TYPE="String">%s</NARRATION><PARTYLEDGERNAME TYPE="String">%s</PARTYLEDGERNAME><ISCANCELLED TYPE="Logical">%s</ISCANCELLED><ISOPTIONAL TYPE="Logical">%s</ISOPTIONAL><ISINVOICE TYPE="Logical">%s</ISINVOICE><PERSISTEDVIEW TYPE="String">%s</PERSISTEDVIEW>`,
		e(v.Number), e(v.Narration), e(v.Party), yn(v.Cancelled), yn(v.Opt), yn(v.Invoice), view)
	if v.Cancelled {
		b.WriteString(`<ALLLEDGERENTRIES.LIST>      </ALLLEDGERENTRIES.LIST></VOUCHER>`)
		return
	}
	for _, l := range v.Lines {
		fmt.Fprintf(b, `<ALLLEDGERENTRIES.LIST><LEDGERNAME TYPE="String">%s</LEDGERNAME><ISDEEMEDPOSITIVE TYPE="Logical">%s</ISDEEMEDPOSITIVE><AMOUNT TYPE="Amount">%s</AMOUNT>`,
			e(l.Ledger), yn(l.Amt < 0), amt(l.Amt))
		if l.Bill != "" {
			fmt.Fprintf(b, `<BILLALLOCATIONS.LIST><NAME TYPE="String">%s</NAME><BILLTYPE TYPE="String">%s</BILLTYPE><AMOUNT TYPE="Amount">%s</AMOUNT></BILLALLOCATIONS.LIST>`, e(l.Bill), l.BillT, amt(l.Amt))
		}
		if l.Ledger == "HDFC Bank" && v.Type == "Receipt" {
			fmt.Fprintf(b, `<BANKALLOCATIONS.LIST><TRANSACTIONTYPE TYPE="String">e-Fund Transfer</TRANSACTIONTYPE><INSTRUMENTNUMBER TYPE="String">%d</INSTRUMENTNUMBER></BANKALLOCATIONS.LIST>`, v.MasterID*7)
		}
		b.WriteString(`</ALLLEDGERENTRIES.LIST>`)
	}
	for _, it := range v.Items {
		unit := "Nos"
		fmt.Fprintf(b, `<ALLINVENTORYENTRIES.LIST><STOCKITEMNAME TYPE="String">%s</STOCKITEMNAME><ISDEEMEDPOSITIVE TYPE="Logical">%s</ISDEEMEDPOSITIVE><RATE TYPE="Rate">%s/%s</RATE><AMOUNT TYPE="Amount">%s</AMOUNT><ACTUALQTY TYPE="Quantity"> %g %s</ACTUALQTY><BILLEDQTY TYPE="Quantity"> %g %s</BILLEDQTY>`,
			e(it.Item), yn(it.Amt < 0), amt(it.Rate), unit, amt(it.Amt), it.Qty, unit, it.Qty, unit)
		fmt.Fprintf(b, `<BATCHALLOCATIONS.LIST><GODOWNNAME TYPE="String">Main Location</GODOWNNAME><BATCHNAME TYPE="String">Primary Batch</BATCHNAME></BATCHALLOCATIONS.LIST>`)
		fmt.Fprintf(b, `<ACCOUNTINGALLOCATIONS.LIST><LEDGERNAME TYPE="String">%s</LEDGERNAME><AMOUNT TYPE="Amount">%s</AMOUNT></ACCOUNTINGALLOCATIONS.LIST></ALLINVENTORYENTRIES.LIST>`, e(it.Ledger), amt(it.Amt))
	}
	b.WriteString(`</VOUCHER>`)
}

// request statistics and a simple cost model (to compare connector versions; not a measure of real Tally)
var (
	statReq   = map[string]int{}
	statBytes int64
	delayMs   = flag.Int("delay-ms", 0, "simulated Tally cost per request (ms)")
	kbUs      = flag.Int("kb-us", 0, "simulated Tally cost per KB of answer (microseconds)")
)

func send(w http.ResponseWriter, s string) {
	statBytes += int64(len(s))
	if *delayMs > 0 || *kbUs > 0 {
		time.Sleep(time.Duration(*delayMs)*time.Millisecond + time.Duration(len(s)/1024**kbUs)*time.Microsecond)
	}
	if *utf8Out {
		w.Header().Set("Content-Type", "text/xml; charset=utf-8")
		w.Write([]byte(s))
		return
	}
	w.Header().Set("Content-Type", "text/xml; charset=utf-16")
	u := utf16.Encode([]rune(s))
	out := make([]byte, len(u)*2)
	for i, v := range u {
		out[2*i], out[2*i+1] = byte(v), byte(v>>8)
	}
	w.Write(out)
}

func e(s string) string {
	var b strings.Builder
	xml.EscapeText(&b, []byte(s))
	return b.String()
}

func yn(b bool) string {
	if b {
		return "Yes"
	}
	return "No"
}

func amt(p int64) string {
	neg := p < 0
	if neg {
		p = -p
	}
	s := fmt.Sprintf("%d.%02d", p/100, p%100)
	if neg {
		return "-" + s
	}
	return s
}

// ---------------------------------------------------------------- stock valuation (simple: quantity × opening rate)

func (c *company) stockValues(to time.Time) map[string]int64 {
	v, _ := c.stockPosition(to)
	return v
}

func (c *company) stockPosition(to time.Time) (map[string]int64, map[string]float64) {
	if to.IsZero() {
		to = time.Date(2100, 1, 1, 0, 0, 0, 0, time.UTC)
	}
	qty := map[string]float64{}
	rate := map[string]float64{}
	for _, it := range c.items {
		qty[it.Name] = it.OpenQty
		if it.OpenQty > 0 {
			rate[it.Name] = float64(it.OpenVal) / it.OpenQty
		}
	}
	for _, v := range c.vouchers {
		if v.Cancelled || v.Opt || v.NonAcc || v.Date.After(to) {
			continue
		}
		for _, it := range v.Items {
			if it.Amt < 0 {
				qty[it.Item] += it.Qty
			} else {
				qty[it.Item] -= it.Qty
			}
		}
	}
	out := map[string]int64{}
	for k, q := range qty {
		out[k] = int64(q * rate[k])
	}
	return out, qty
}

// ---------------------------------------------------------------- imports (vouchers and ledgers)

type xnode struct {
	XMLName xml.Name
	Attrs   []xml.Attr `xml:",any,attr"`
	Text    string     `xml:",chardata"`
	Nodes   []xnode    `xml:",any"`
}

func (n *xnode) attr(k string) string {
	for _, a := range n.Attrs {
		if strings.EqualFold(a.Name.Local, k) {
			return a.Value
		}
	}
	return ""
}
func (n *xnode) val(k string) string {
	for i := range n.Nodes {
		if strings.EqualFold(n.Nodes[i].XMLName.Local, k) {
			return strings.TrimSpace(n.Nodes[i].Text)
		}
	}
	return ""
}
func (n *xnode) all(k string) []*xnode {
	var out []*xnode
	for i := range n.Nodes {
		if strings.EqualFold(n.Nodes[i].XMLName.Local, k) {
			out = append(out, &n.Nodes[i])
		}
	}
	return out
}
func (n *xnode) find(k string) *xnode {
	if strings.EqualFold(n.XMLName.Local, k) {
		return n
	}
	for i := range n.Nodes {
		if f := n.Nodes[i].find(k); f != nil {
			return f
		}
	}
	return nil
}

func decodeBody(b []byte) string {
	if len(b) > 1 && b[1] == 0 {
		u := make([]uint16, len(b)/2)
		for i := range u {
			u[i] = uint16(b[2*i]) | uint16(b[2*i+1])<<8
		}
		return string(utf16.Decode(u))
	}
	return string(b)
}

func parseAmt(s string) int64 {
	s = strings.TrimSpace(s)
	neg := strings.HasPrefix(s, "-")
	s = strings.TrimPrefix(s, "-")
	parts := strings.SplitN(s, ".", 2)
	ip, _ := strconv.ParseInt(parts[0], 10, 64)
	var fp int64
	if len(parts) == 2 {
		f := (parts[1] + "00")[:2]
		fp, _ = strconv.ParseInt(f, 10, 64)
	}
	v := ip*100 + fp
	if neg {
		v = -v
	}
	return v
}

func handleImport(txt string) string {
	var root xnode
	if err := xml.Unmarshal([]byte(txt), &root); err != nil {
		return `<RESPONSE><CREATED>0</CREATED><ERRORS>1</ERRORS><LINEERROR>Bad XML: ` + e(err.Error()) + `</LINEERROR></RESPONSE>`
	}
	cmp := root.find("SVCURRENTCOMPANY")
	var c *company
	for _, x := range companies {
		if cmp != nil && strings.EqualFold(x.Name, strings.TrimSpace(cmp.Text)) {
			c = x
		}
	}
	if c == nil {
		return `<RESPONSE><CREATED>0</CREATED><ERRORS>1</ERRORS><LINEERROR>Could not find Company</LINEERROR></RESPONSE>`
	}
	msg := root.find("TALLYMESSAGE")
	created, errs := 0, 0
	var lastID int64
	var lineErrs []string
	ledgerOK := func(n string) bool {
		if rejectLedger != "" && strings.EqualFold(n, rejectLedger) {
			return false
		}
		for _, l := range c.ledgers {
			if strings.EqualFold(l.Name, n) {
				return true
			}
		}
		return false
	}
	for i := range msg.Nodes {
		obj := &msg.Nodes[i]
		switch strings.ToUpper(obj.XMLName.Local) {
		case "LEDGER":
			name := obj.attr("NAME")
			parent := obj.val("PARENT")
			okParent := false
			for _, g := range c.groups {
				if strings.EqualFold(g.Name, parent) {
					okParent = true
				}
			}
			if ledgerOK(name) || !okParent {
				errs++
				lineErrs = append(lineErrs, fmt.Sprintf("Ledger '%s': group '%s' does not exist or ledger already exists", name, parent))
				continue
			}
			a := c.next()
			c.ledgers = append(c.ledgers, ledger{Name: name, Parent: parent, GSTIN: obj.val("PARTYGSTIN"), State: obj.val("LEDSTATENAME"), Alter: a, MID: 5000 + a})
			c.altMst = a
			created++
		case "VOUCHER":
			v := &voucher{Type: obj.val("VOUCHERTYPENAME"), Number: obj.val("VOUCHERNUMBER"), Narration: obj.val("NARRATION"),
				Party: obj.val("PARTYLEDGERNAME"), Invoice: obj.val("ISINVOICE") == "Yes"}
			if v.Type == "" {
				v.Type = obj.attr("VCHTYPE")
			}
			v.Date, _ = time.Parse("20060102", obj.val("DATE"))
			problem := ""
			typeOK := false
			for _, t := range c.vtypes {
				if strings.EqualFold(t[0], v.Type) {
					typeOK = true
				}
			}
			if !typeOK {
				problem = fmt.Sprintf("Voucher Type '%s' does not exist!", v.Type)
			}
			if v.Date.Before(c.BooksFrom) {
				problem = "Voucher date is before Books Beginning date"
			}
			if *eduMode && v.Date.Day() != 1 && v.Date.Day() != 2 && v.Date.Day() != 31 {
				problem = fmt.Sprintf("Voucher date is missing for: '%s' voucher %s.  Verify the data, resolve errors (if any) and retry Split.", v.Type, v.Number)
			}
			var sum int64
			for _, tag := range []string{"ALLLEDGERENTRIES.LIST", "LEDGERENTRIES.LIST"} {
				for _, l := range obj.all(tag) {
					name := l.val("LEDGERNAME")
					a := parseAmt(l.val("AMOUNT"))
					if !ledgerOK(name) {
						problem = fmt.Sprintf("Ledger '%s' does not exist!", name)
					}
					ln := line{Ledger: name, Amt: a}
					if b := l.all("BILLALLOCATIONS.LIST"); len(b) > 0 {
						ln.Bill, ln.BillT = b[0].val("NAME"), b[0].val("BILLTYPE")
					}
					v.Lines = append(v.Lines, ln)
					sum += a
				}
			}
			for _, it := range obj.all("ALLINVENTORYENTRIES.LIST") {
				name := it.val("STOCKITEMNAME")
				found := false
				for _, x := range c.items {
					if strings.EqualFold(x.Name, name) {
						found = true
					}
				}
				if !found {
					problem = fmt.Sprintf("Stock Item '%s' does not exist!", name)
				}
				q, _ := strconv.ParseFloat(strings.Fields(strings.TrimSpace(it.val("ACTUALQTY")) + " 0")[0], 64)
				a := parseAmt(it.val("AMOUNT"))
				led := ""
				if al := it.all("ACCOUNTINGALLOCATIONS.LIST"); len(al) > 0 {
					led = al[0].val("LEDGERNAME")
					if !ledgerOK(led) {
						problem = fmt.Sprintf("Ledger '%s' does not exist!", led)
					}
				}
				v.Items = append(v.Items, invLine{Item: name, Qty: q, Amt: a, Ledger: led, Rate: parseAmt(strings.Split(it.val("RATE"), "/")[0])})
				sum += a
			}
			if problem == "" && sum != 0 {
				problem = fmt.Sprintf("Voucher totals do not match! Dr: %s Cr: %s", amt(0), amt(sum))
			}
			if problem != "" {
				errs++
				lineErrs = append(lineErrs, problem)
				continue
			}
			c.nextMaster++
			v.MasterID, v.AlterID = c.nextMaster, c.next()
			v.GUID = fmt.Sprintf("%s-%08x", c.GUID[:8], c.nextMaster)
			if *keepRemote && obj.attr("REMOTEID") != "" {
				v.GUID = obj.attr("REMOTEID")
			}
			if v.Number == "" {
				v.Number = fmt.Sprintf("A%d", v.MasterID)
			}
			c.vouchers[v.GUID] = v
			c.altVch = c.alter
			lastID = v.MasterID
			created++
		}
	}
	var b strings.Builder
	fmt.Fprintf(&b, `<RESPONSE><CREATED>%d</CREATED><ALTERED>0</ALTERED><DELETED>0</DELETED><LASTVCHID>%d</LASTVCHID><LASTMID>0</LASTMID><COMBINED>0</COMBINED><IGNORED>0</IGNORED><ERRORS>%d</ERRORS><CANCELLED>0</CANCELLED><EXCEPTIONS>0</EXCEPTIONS>`, created, lastID, errs)
	for _, l := range lineErrs {
		fmt.Fprintf(&b, `<LINEERROR>%s</LINEERROR>`, e(l))
	}
	b.WriteString(`</RESPONSE>`)
	return b.String()
}

// manualAt is the hand-entered closing stock that applies on a date (latest entry on or before it).
func (c *company) manualAt(d time.Time) int64 {
	v := int64(54460000)
	for _, m := range c.manual {
		if !m.Date.After(d) {
			v = m.Value
		}
	}
	return v
}

func pick(a, b int64) int64 {
	if a != 0 {
		return a
	}
	return b
}

// stockSummary imitates the Data export of Tally's Stock Summary report: one DSPACCNAME + DSPSTKINFO pair per
// top line (here every item sits under Primary), closing value as at SVTODATE, negative like Tally's export.
func stockSummary(q req) string {
	var c *company
	for _, x := range companies {
		if strings.EqualFold(x.Name, q.Company) {
			c = x
		}
	}
	if c == nil {
		return `<ENVELOPE><HEADER><VERSION>1</VERSION><STATUS>0</STATUS></HEADER><BODY><DATA><LINEERROR>Could not find Company</LINEERROR></DATA></BODY></ENVELOPE>`
	}
	to, _ := time.Parse("20060102", q.To)
	vals, qtys := c.stockPosition(to)
	var b bytes.Buffer
	b.WriteString("<ENVELOPE>")
	for _, it := range c.items {
		fmt.Fprintf(&b, `<DSPACCNAME><DSPDISPNAME>%s</DSPDISPNAME></DSPACCNAME><DSPSTKINFO><DSPSTKCL><DSPCLQTY>%g %s</DSPCLQTY><DSPCLRATE></DSPCLRATE><DSPCLAMTA>%s</DSPCLAMTA></DSPSTKCL></DSPSTKINFO>`,
			e(it.Name), qtys[it.Name], it.Unit, amt(-vals[it.Name]))
	}
	b.WriteString("</ENVELOPE>")
	return b.String()
}

// empSignIn imitates Balantro's /api/v1/emp_sign_in (SessionsController::emp_login) for the connector tests.
func empSignIn(w http.ResponseWriter, r *http.Request) {
	var in struct{ Email, Password string }
	w.Header().Set("Content-Type", "application/json")
	if err := json.NewDecoder(r.Body).Decode(&in); err != nil || in.Email == "" || in.Password == "" {
		w.WriteHeader(422)
		fmt.Fprint(w, `{"status":422,"errors":{"email":["The email field is required."]}}`)
		return
	}
	users := map[string]struct {
		id         int
		pw, typ    string
		role       int
		blockedIP  bool
	}{
		"deo@demo.test":     {501, "Demo@123", "DataEntryOperator", 4, false},
		"manager@demo.test": {502, "Demo@123", "Manager", 2, false},
		"quote@demo.test":   {503, `Pa"ss\word`, "DataEntryOperator", 4, false},
		"remote@demo.test":  {504, "Demo@123", "DataEntryOperator", 4, true},
		"other@demo.test":   {505, "Demo@123", "DataEntryOperator", 4, false},
	}
	u, ok := users[strings.ToLower(in.Email)]
	if !ok || u.pw != in.Password {
		w.WriteHeader(401)
		fmt.Fprint(w, `{"status":401,"error":"Invalid email or password"}`)
		return
	}
	if u.blockedIP {
		w.WriteHeader(403)
		fmt.Fprint(w, `{"status":403,"error":"Access denied. Your IP address is not whitelisted."}`)
		return
	}
	enc := base64.RawURLEncoding
	tok := enc.EncodeToString([]byte(`{"typ":"JWT","alg":"HS256"}`)) + "." +
		enc.EncodeToString([]byte(fmt.Sprintf(`{"sub":"%d","exp":%d}`, u.id, time.Now().Add(time.Hour).Unix()))) + ".c2ln"
	out := map[string]any{"status": 200, "message": "Login successful", "token": tok, "token_type": "bearer", "expires_in": 3600,
		"user": map[string]any{"id": u.id, "email": in.Email, "role": u.role, "type": u.typ, "name": "Test " + u.typ, "is_active": true, "guid": nil}}
	json.NewEncoder(w).Encode(out)
}

// change2425 edits (quantity and amount of an item invoice) or deletes a voucher dated in FY 2024-25 - a change to
// "older" data, for the daily stock and deleted-voucher tests.
func change2425(kind string) http.HandlerFunc {
	return func(w http.ResponseWriter, r *http.Request) {
		mu.Lock()
		defer mu.Unlock()
		c := companies[0]
		from, to := time.Date(2024, 4, 1, 0, 0, 0, 0, time.UTC), time.Date(2025, 3, 31, 0, 0, 0, 0, time.UTC)
		var keys []string
		for k, v := range c.vouchers {
			if v.Date.Before(from) || v.Date.After(to) || v.Cancelled || v.Opt {
				continue
			}
			if (kind == "edit" || kind == "move") && (len(v.Items) == 0 || v.Type != "Sales" && v.Type != "Sales GST") {
				continue
			}
			keys = append(keys, k)
		}
		sort.Strings(keys)
		if len(keys) == 0 {
			fmt.Fprint(w, "none\n")
			return
		}
		v := c.vouchers[keys[rng.Intn(len(keys))]]
		if kind == "swap" {
			// one deleted, one added in the same year: the number of vouchers does not change
			delete(c.vouchers, v.GUID)
			var nv *voucher
			for nv == nil || len(nv.Items) == 0 {
				nv = c.randomVoucher(time.Date(2024, 11, 20, 0, 0, 0, 0, time.UTC), []string{"Patel & Sons"}, map[string]int{})
			}
			nv.Number = "SWAP-" + strconv.FormatInt(nv.MasterID, 10)
			c.vouchers[nv.GUID] = nv
			c.altVch = c.alter
			fmt.Fprintf(w, "deleted %s %s, added %s %s %s\n", v.GUID, v.Date.Format("2006-01-02"), nv.GUID, nv.Date.Format("2006-01-02"), nv.Type)
			return
		}
		if kind == "move" {
			old := v.Date
			v.Date = time.Date(2024, 4, 3, 0, 0, 0, 0, time.UTC)
			if old.Equal(v.Date) {
				v.Date = time.Date(2024, 4, 4, 0, 0, 0, 0, time.UTC)
			}
			v.AlterID = c.next()
			c.altVch = c.alter
			fmt.Fprintf(w, "moved %s %s from %s to %s\n", v.GUID, v.Type, old.Format("2006-01-02"), v.Date.Format("2006-01-02"))
			return
		}
		if kind == "delete" {
			delete(c.vouchers, v.GUID)
			fmt.Fprintf(w, "deleted %s %s %s %s\n", v.GUID, v.Date.Format("2006-01-02"), v.Type, v.Number)
			return
		}
		// sales item invoice: one more unit of the first item; the party pays the extra amount
		it := &v.Items[0]
		extra := it.Rate
		if extra == 0 {
			extra = 10000
		}
		it.Qty++
		it.Amt += extra
		for i := range v.Lines {
			if v.Lines[i].Ledger == v.Party {
				v.Lines[i].Amt -= extra
				break
			}
		}
		v.AlterID = c.next()
		c.altVch = c.alter
		fmt.Fprintf(w, "edited %s %s %s %s (+1 %s)\n", v.GUID, v.Date.Format("2006-01-02"), v.Type, v.Number, it.Item)
	}
}

// countReply answers the 1.3 voucher count request (Company collection with method TSCount = number of vouchers dated in the range).
var itemBump int64

var eduMode = flag.Bool("edu", false, "behave like Tally in Educational mode: only the 1st, 2nd and 31st of a month are accepted")

var countFail = flag.Bool("no-count", false, "answer the voucher count request like an old Tally (no TSCOUNT)")

func countReply(txt string) string {
	var out bytes.Buffer
	out.WriteString(`<ENVELOPE><HEADER><VERSION>1</VERSION><STATUS>1</STATUS></HEADER><BODY><DESC></DESC><DATA><COLLECTION>`)
	txt = html.UnescapeString(txt)
	m := reName.FindStringSubmatch(txt)
	d := reCountDates.FindStringSubmatch(txt)
	for _, c := range companies {
		if m == nil || !strings.EqualFold(strings.ReplaceAll(m[1], `""`, `"`), c.Name) {
			continue
		}
		if *countFail || d == nil {
			fmt.Fprintf(&out, `<COMPANY NAME="%s"><NAME TYPE="String">%s</NAME></COMPANY>`, e(c.Name), e(c.Name))
			continue
		}
		from, _ := time.Parse("2-Jan-2006", d[1])
		to, _ := time.Parse("2-Jan-2006", d[2])
		n := 0
		for _, v := range c.vouchers {
			if !v.Date.Before(from) && !v.Date.After(to) {
				n++
			}
		}
		fmt.Fprintf(&out, `<COMPANY NAME="%s"><NAME TYPE="String">%s</NAME><TSCOUNT TYPE="Number"> %d</TSCOUNT></COMPANY>`, e(c.Name), e(c.Name), n)
	}
	out.WriteString(`</COLLECTION></DATA></BODY></ENVELOPE>`)
	return out.String()
}

// ---------------------------------------------------------------- 1.7.14 tests: non-accounting vouchers
// /mock/addspecial?kind=so|po|socustom|receiptorder|dnposting|pdcounted|pdnot|journal&date=YYYYMMDD[&amt=rupees][&like=GUID]
// Adds one voucher to company 0. "like" copies the ledger lines of another voucher (same ledgers and amounts).
func addSpecial(w http.ResponseWriter, r *http.Request) {
	mu.Lock()
	defer mu.Unlock()
	c := companies[0]
	q := r.URL.Query()
	d, err := time.Parse("20060102", q.Get("date"))
	if err != nil {
		http.Error(w, "date", 400)
		return
	}
	base := int64(100000 + rng.Intn(900000)) * 100
	if a := q.Get("amt"); a != "" {
		x, _ := strconv.ParseInt(a, 10, 64)
		base = x * 100
	}
	tax := base * 9 / 100
	c.nextMaster++
	v := &voucher{GUID: fmt.Sprintf("%s-%08x", c.GUID[:8], c.nextMaster), MasterID: c.nextMaster, AlterID: c.next(), Date: d}
	v.Number = fmt.Sprintf("SP/%d", c.nextMaster)
	debtor, creditor := "Patel & Sons", "Tata Steel Ltd"
	sale := []line{{Ledger: debtor, Amt: -(base + 2*tax)}, {Ledger: "Sales GST 18%", Amt: base}, {Ledger: "CGST", Amt: tax}, {Ledger: "SGST", Amt: tax}}
	purchase := []line{{Ledger: "Purchase GST 18%", Amt: -base}, {Ledger: "IGST", Amt: -2 * tax}, {Ledger: creditor, Amt: base + 2*tax}}
	switch q.Get("kind") {
	case "so":
		v.Type, v.Lines, v.NonAcc, v.Party = "Sales Order", sale, true, debtor
	case "po":
		v.Type, v.Lines, v.NonAcc, v.Party = "Purchase Order", purchase, true, creditor
	case "socustom":
		v.Type, v.Lines, v.NonAcc, v.Party = "Customer Order Book", sale, true, debtor
	case "receiptorder":
		v.Type, v.Party = "Order Advance Receipt", debtor
		v.Lines = []line{{Ledger: "HDFC Bank", Amt: -base}, {Ledger: debtor, Amt: base}}
	case "dnposting":
		v.Type, v.Lines, v.Party = "Delivery Note", sale, debtor // a Delivery Note this company posts to ledgers: Tally counts it
	case "pdcounted":
		v.Type, v.PostDated, v.Party = "Payment", true, creditor
		v.Lines = []line{{Ledger: creditor, Amt: -base}, {Ledger: "HDFC Bank", Amt: base}}
	case "pdnot":
		v.Type, v.PostDated, v.NonAcc, v.Party = "Payment", true, true, creditor
		v.Lines = []line{{Ledger: creditor, Amt: -base}, {Ledger: "HDFC Bank", Amt: base}}
	case "journal":
		v.Type = "Journal"
		v.Lines = []line{{Ledger: "Rent", Amt: -base}, {Ledger: "Cash", Amt: base}}
	default:
		http.Error(w, "kind", 400)
		return
	}
	if like := q.Get("like"); like != "" {
		if o, ok := c.vouchers[like]; ok {
			v.Lines = append([]line(nil), o.Lines...)
			v.Party = o.Party
		}
	}
	c.vouchers[v.GUID] = v
	c.altVch = c.alter
	fmt.Fprintf(w, "%s\n", v.GUID)
}

// /mock/setvch?guid=X[&nonacc=0|1][&postdated=0|1][&alter=1][&delete=1]
func setVch(w http.ResponseWriter, r *http.Request) {
	mu.Lock()
	defer mu.Unlock()
	c := companies[0]
	q := r.URL.Query()
	v, ok := c.vouchers[q.Get("guid")]
	if !ok {
		http.Error(w, "no such voucher", 404)
		return
	}
	if q.Get("delete") == "1" {
		delete(c.vouchers, v.GUID)
		fmt.Fprintf(w, "deleted\n")
		return
	}
	if x := q.Get("nonacc"); x != "" {
		v.NonAcc = x == "1"
	}
	if x := q.Get("postdated"); x != "" {
		v.PostDated = x == "1"
	}
	if q.Get("alter") == "1" {
		v.AlterID = c.next()
		c.altVch = c.alter
	}
	fmt.Fprintf(w, "ok %d\n", v.AlterID)
}
