import csv, math, sys, collections
SRC, OUT = sys.argv[1], sys.argv[2]
rows = list(csv.DictReader(open(SRC, encoding='utf-8-sig')))
cols = list(rows[0].keys())

TIER_MULT = {'Cheap':1.0,'Basic':1.6,'Standard':2.5,'Advanced':4.0,'Luxury':7.0}
TIER_MARGIN = {'Cheap':2.4,'Basic':2.5,'Standard':2.6,'Advanced':2.8,'Luxury':3.0}  # MSRP at least 2.4x cost, more in higher tiers
MIN_MARGIN = 2.4
TIER_DELIV = {'Cheap':45,'Basic':60,'Standard':75,'Advanced':90,'Luxury':120}
BRANDS = {'Captura':('Advanced',1.15,'Captura franchise line'), 'Persona':('Advanced',1.1,'Persona franchise line'),
          'Shanne':('Standard',1.0,'Shanne brand line (no franchise)'), 'Addis':('Advanced',1.3,'Addis franchise (rare)')}

def cats(r): return [c.strip() for c in r['categories'].split('|') if c.strip()]
def tier_of(cs):
    for c in cs:
        for t in TIER_MULT:
            if c.lower()==t.lower(): return t, None
    for c in cs:
        if c in BRANDS: return BRANDS[c][0], c
    return 'Cheap', None

def msrp_round(x):
    if x < 1: return round(x*4)/4
    if x < 10: return math.ceil(x) - 0.01
    if x < 100: return math.ceil(x) - 0.01
    return math.ceil(x/5)*5 - 0.01

# Cheap-tier wholesale cost (dollars per one) and margin group, by type keyword (first match wins).
BASE = [
 # clothing
 ('Tank Tops',3.5,'clothing'),('T-Shirts',4,'clothing'),('Long Sleeve Button Downs',8,'clothing'),('Long Sleeves',5,'clothing'),
 ('Button Downs',7,'clothing'),('Hoodies',10,'clothing'),('Jackets',14,'clothing'),('Jeans',9,'clothing'),('Cargo Shorts',7,'clothing'),
 ('Sports Shorts',5,'clothing'),('Sleeveless Long Dress Backless',13,'clothing'),('Sleeveless Long Dress',12,'clothing'),
 ('Sleeveless Short Dress Backless',10,'clothing'),('Sleeveless Short Dress',9,'clothing'),
 # shoes
 ('Flip-Flops',6,'shoes'),('Sandles',8,'shoes'),('Low Cuts',14,'shoes'),('High Tops',18,'shoes'),
 # cosmetics
 ('LipSticks',3,'cosmetics'),('Mirrors',3,'cosmetics'),('Perfume',6,'cosmetics'),('cologne',6,'cosmetics'),
 # electronics
 ('Cameras',60,'electronics'),('Phones',45,'electronics'),
 # food
 ('Liquor',9,'food'),('Snacks',1,'food'),('Sodas',1,'food'),
 # bags, toys, workout
 ('Bags',12,'accessories'),('Action Figures',5,'toys'),
 ('Dumpbells',12,'sports'),('Dumbbells',12,'sports'),
]
NAMED = {  # by item name: cheap-tier cost, group
 'Crowbar':(8,'hardware'),'Flashlight':(6,'hardware'),'Hammer2':(9,'hardware'),'Hatchet2':(12,'hardware'),'Saw':(11,'hardware'),
 'ScrewDriverRed':(3,'hardware'),'Shovel':(14,'hardware'),'SledgeHammer2':(22,'hardware'),'TapeMeasurer':(5,'hardware'),
 'KitchenKnifeBrown':(4,'kitchen'),'Spatula':(2,'kitchen'),'Pan':(9,'kitchen'),'Pan2':(12,'kitchen'),'Pot':(14,'kitchen'),
 'Bat':(10,'misc'),'Binoculars':(25,'misc'),'Briefcase':(30,'misc'),'Plunger':(4,'misc'),'ToothbrushBlue':(1,'misc'),
 'Book1':(5,'books'),'Book2':(6,'books'),'Book3':(5,'books'),'Book4':(7,'books'),'Book5':(8,'books'),
 'BoardGame':(9,'toys'),'ToyHelicopter':(14,'toys'),'Train':(8,'toys'),'toy_001':(6,'toys'),'Pipe':(5,'toys'),
 'Makeup1':(5,'cosmetics'),'Makeup2':(7,'cosmetics'),'Makeup3':(10,'cosmetics'),'Makeup4':(4,'cosmetics'),'Makeup5':(3,'cosmetics'),
 'Puffer':(3,'cosmetics'),
 'Dumbbell':(12,'sports'),'Dumbell 1':(18,'sports'),'Dumbell 2':(40,'sports'),
 # furniture & appliances (customers buy these)
 'Microwave Oven':(45,'furniture'),'Washing':(220,'furniture'),'Bathroom Item':(15,'furniture'),'Kitchen Chair':(25,'furniture'),
 'Lounge Chair':(70,'furniture'),'Chair':(35,'furniture'),'Coffee Machine':(30,'furniture'),'Dresser':(90,'furniture'),
 'TV':(150,'electronics'),'Bed':(180,'furniture'),'Tv Wall':(160,'furniture'),'Fridge':(300,'furniture'),'Kitchen Sink':(140,'furniture'),
 'Musical Instrument':(600,'furniture'),'Bookshelf':(70,'furniture'),'Sofa':(220,'furniture'),'Table':(80,'furniture'),
 'Scratching Post':(20,'furniture'),'Coffee Table':(50,'furniture'),'TV Stand':(60,'furniture'),'Desk':(90,'furniture'),
 'Office Table':(70,'furniture'),'Side Table':(30,'furniture'),'Toy':(25,'toys'),'Air Hockey':(250,'furniture'),
 'Training Item':(180,'sports'),
}
# Only ever raises the margin (MSRP stays at least 2.4x): cosmetics, books and bags run a little richer.
MARGIN_GROUP = {'clothing':1.0,'shoes':1.0,'cosmetics':1.15,'electronics':1.0,'food':1.0,'accessories':1.05,'toys':1.0,
                'sports':1.0,'hardware':1.0,'kitchen':1.0,'misc':1.0,'books':1.05,'furniture':1.0}
# Store fixtures: what players pay (customers don't buy them). MSRP: resale between players (cost x 1.25).
FIXTURES = {
 'Shelf 1':(120,90),'Shelf 2':(80,90),'Shelf 3':(50,75),'Shelf 4':(70,75),'Shelf 5':(40,60),'Shelf 6':(250,120),
 'Cloth Rack':(90,90),'Tall Rack':(140,90),'Maniq':(120,90),'Display Shoe':(35,60),
 'Cheap Counter':(300,150),'Counter Auto Card':(900,180),
 'Small Window':(150,120),'Big Window':(300,120),'Bigt TALL Window':(260,120),
 'Door':(180,120),'Doorway':(120,90),'Curved Doorway':(200,120),'Tall Doorway':(160,120),
 'Fancy Wall Kits':(350,120),'Wooden Stakes Wall Kit':(200,120),
}
LEAVE = {'box','Shipment','Shipment Lrg','Shipment Med','Shipment Small','shipment','Shop Monitor','Open Close Button','Test Paint','Paint Shipment'}

notes_extra = {
 'toy_001':'Its model measures about 30 x 22 x 60 m: a scale problem in the prefab (check the model/import scale).',
 'Side Table':'Its size reads 1.28 x 1.28 x 8.06 m: probably a stray child or a scale problem.',
 'Dumbell 2':'1.5 m long: priced as a big barbell set; check it is meant to be that big.',
 'Bookshelf':'Uncommon, special market only (not in the shop).',
 'SmartPhoneWhite':'Tagged Luxury, so it unlocks at level 40 and needs the Electronics license: priced as a high-end phone.',
 'TV':'Tagged Electronics as well as furniture, so it needs the Electronics license.',
}

out = []
stats = collections.defaultdict(list)
for r in rows:
    r = dict(r)
    name = r['name']; cs = cats(r); kind = r['kind']
    if kind.startswith('crate (made'):
        r['notes'] = r.get('notes') or 'Copies its product (set on the product; run Update Item Catalog after importing).'
        out.append(r); continue
    if name in LEAVE:
        r['notes'] = 'Not sold (shipping box, staff item or test): left as it is.'
        out.append(r); continue
    if name in FIXTURES:
        cost, dl = FIXTURES[name]
        r['new_price'] = str(cost); r['new_market_price'] = f"{cost*1.25:.2f}"; r['new_delivery_seconds'] = str(dl)
        r['notes'] = 'Store fixture: priced against starting money ($400-750) and store prices. MSRP = resale between players.'
        out.append(r); continue
    tier, brand = tier_of(cs)
    base = None; group = None
    if name in NAMED: base, group = NAMED[name]
    else:
        for key, b, g in BASE:
            if key in cs: base, group = b, g; break
    if base is None:
        r['notes'] = 'No rule matched: left as it is.'
        out.append(r); continue
    mult = TIER_MULT[tier]; margin = TIER_MARGIN[tier] * MARGIN_GROUP[group]
    note = []
    if brand:
        bt, bm, why = BRANDS[brand]
        mult *= bm; margin *= 1.1; note.append(why)
    rare = r['rarity'] in ('Rare','Epic','Legendary')
    if r['rarity'] == 'Uncommon': mult *= 1.2
    if rare: mult *= 1.5; margin *= 1.15
    cost = base * mult
    price = max(1, int(round(cost)))
    margin = max(MIN_MARGIN, margin)
    msrp = msrp_round(price * margin)
    # delivery: by tier, size and kind
    dl = TIER_DELIV[tier] if not brand else 90
    sc = r['size_class']
    if group == 'furniture' or sc in ('Large',) : dl = max(dl, 150)
    if sc == 'Medium' and group in ('furniture','sports','electronics'): dl = max(dl, 120)
    if group == 'electronics': dl += 30
    if rare: dl += 60
    if price >= 300: dl = max(dl, 240)
    r['new_price'] = str(price); r['new_market_price'] = f"{msrp:.2f}"; r['new_delivery_seconds'] = str(dl)
    note.insert(0, f"{tier} {group}, cost ${price}, MSRP {msrp/price:.2f}x")
    if name in notes_extra: note.append(notes_extra[name])
    r['notes'] = '; '.join(note)
    stats[(group, tier)].append((price, msrp))
    out.append(r)

with open(OUT, 'w', newline='', encoding='utf-8-sig') as f:
    w = csv.DictWriter(f, fieldnames=cols); w.writeheader(); w.writerows(out)
for k in sorted(stats): 
    v = stats[k]; print(k, len(v), 'cost', min(p for p,_ in v), '-', max(p for p,_ in v), 'msrp', min(m for _,m in v), '-', max(m for _,m in v))
print('unchanged', sum(1 for r in out if not r.get('new_price')))
