async function testBilling() {
    const res = await fetch("http://localhost:5000/api/meters");
    const meters = await res.json();
    console.log("Загружено счётчиков:", meters.length);
    console.log("Показания первого счётчика:", meters[0]?.readings);
}

testBilling();
